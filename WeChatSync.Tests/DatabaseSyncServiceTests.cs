using System;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;
using WeChatSync.RowSync;
using WeChatSync.Tests.TestSupport;
using Xunit;

namespace WeChatSync.Tests
{
    public class DatabaseSyncServiceTests
    {
        private static DatabaseSyncService CreateService(
            EncryptedWeChatFixture fixture,
            InMemoryRowSyncTransport transport,
            FakeSyncClock clock = null)
        {
            var config = new SyncConfig
            {
                RootSearchPath = fixture.Root,
                StateDirectory = fixture.StateDirectory,
                RetryDelay = TimeSpan.Zero,
                DatabaseTodayDelay = TimeSpan.Zero,
                DatabaseBacklogDelay = TimeSpan.Zero,
                DatabaseRowBatchSize = 100,
                DatabaseBacklogBatchSize = 20,
            };
            return new DatabaseSyncService(
                config,
                transport,
                wxid => fixture.KeyHex,
                () => false,
                wxid => { },
                new SyncGate(),
                clock ?? new FakeSyncClock());
        }

        [Fact]
        public void RealtimeChange_ReadsNewRowsAndCommitsCursorAfterSuccess()
        {
            using (var fixture = new EncryptedWeChatFixture())
            using (var transport = new InMemoryRowSyncTransport())
            using (var service = CreateService(fixture, transport))
            {
                service.Start();
                var now = EncryptedWeChatFixture.TodayStartUnix() + 100;
                fixture.InsertMessage(1, now, "first");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                var first = transport.WaitForBatch(1);
                var firstRows = PayloadRows(first.PayloadJson);
                Assert.Single(firstRows);
                Assert.Equal("first", ValueText(firstRows[0], "content"));

                fixture.InsertMessage(2, now + 1, "second");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                var second = transport.WaitForBatch(2);
                var secondRows = PayloadRows(second.PayloadJson);
                Assert.Single(secondRows);
                Assert.Equal("second", ValueText(secondRows[0], "content"));
            }
        }

        [Fact]
        public void FailedUpload_DoesNotAdvanceCursor_AndRetriesSameRows()
        {
            using (var fixture = new EncryptedWeChatFixture())
            using (var transport = new InMemoryRowSyncTransport())
            using (var service = CreateService(fixture, transport))
            {
                service.Start();
                transport.EnqueueResponse(false, null);
                fixture.InsertMessage(1, EncryptedWeChatFixture.TodayStartUnix() + 200, "first");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);

                var retry = transport.WaitForBatch(2);
                var first = transport.Snapshot()[0];
                Assert.Equal("first", ValueText(PayloadRows(first.PayloadJson)[0], "content"));
                Assert.Equal("first", ValueText(PayloadRows(retry.PayloadJson)[0], "content"));

                fixture.InsertMessage(2, EncryptedWeChatFixture.TodayStartUnix() + 201, "second");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                var third = transport.WaitForBatch(3);
                var rows = PayloadRows(third.PayloadJson);
                Assert.Single(rows);
                Assert.Equal("second", ValueText(rows[0], "content"));
            }
        }

        [Fact]
        public void InFlightChange_IsCoalescedIntoDirtyRerun_NotDropped()
        {
            using (var fixture = new EncryptedWeChatFixture())
            using (var transport = new InMemoryRowSyncTransport())
            using (var service = CreateService(fixture, transport))
            {
                var release = new ManualResetEventSlim(false);
                transport.EnqueueHandler((accountId, payload) =>
                {
                    Assert.True(release.Wait(5000));
                    return new RowSyncRawResponse
                    {
                        IsSuccessStatusCode = true,
                        Body = "{\"applied\":1,\"watermarks\":1,\"indexErrors\":[]}"
                    };
                });
                service.Start();
                fixture.InsertMessage(1, EncryptedWeChatFixture.TodayStartUnix() + 300, "first");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                transport.WaitForBatch(1);

                fixture.InsertMessage(2, EncryptedWeChatFixture.TodayStartUnix() + 301, "second");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                release.Set();

                var second = transport.WaitForBatch(2);
                var rows = PayloadRows(second.PayloadJson);
                Assert.Single(rows);
                Assert.Equal("second", ValueText(rows[0], "content"));
            }
        }

        [Fact]
        public void BatchOutcome_ParsesAppliedAndIndexErrors_On2xx()
        {
            using (var fixture = new EncryptedWeChatFixture())
            using (var transport = new InMemoryRowSyncTransport())
            using (var service = CreateService(fixture, transport))
            {
                transport.EnqueueResponse(
                    true,
                    "{\"applied\":3,\"watermarks\":1,\"indexErrors\":[{\"table\":\"message_fts_v4_0\",\"rowId\":7,\"message\":\"fts failed\"}]}");
                service.Start();
                fixture.InsertMessage(1, EncryptedWeChatFixture.TodayStartUnix() + 400, "hello");
                service.OnDatabaseFileChanged(fixture.AccountId, "db_storage/message/message_0.db", fixture.MessageDbPath);
                transport.WaitForBatch(1);

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline
                       && (service.LastBatchOutcome == null || service.LastBatchOutcome.Applied != 3))
                {
                    Thread.Sleep(10);
                }

                Assert.NotNull(service.LastBatchOutcome);
                Assert.True(service.LastBatchOutcome.Success);
                Assert.Equal(3, service.LastBatchOutcome.Applied);
                Assert.Equal(1, service.LastBatchOutcome.Watermarks);
                var error = Assert.Single(service.LastBatchOutcome.IndexErrors);
                Assert.Equal("message_fts_v4_0", error.Table);
                Assert.Equal(7, error.RowId);
                Assert.Equal("fts failed", error.Message);
            }
        }

        [Fact]
        public void RequestRescan_RunsTodayModeForMessageDatabase_OnlyReadsTodayRows()
        {
            using (var fixture = new EncryptedWeChatFixture())
            using (var transport = new InMemoryRowSyncTransport())
            using (var service = CreateService(fixture, transport))
            {
                service.Start();
                var dayStart = EncryptedWeChatFixture.TodayStartUnix();
                fixture.InsertMessage(1, dayStart - 3600, "yesterday");
                fixture.InsertMessage(2, dayStart + 10, "today");
                service.RequestRescan();

                var batch = transport.WaitForBatchContaining("db_storage/message/message_0.db");
                var rows = PayloadRows(batch.PayloadJson);
                Assert.Single(rows);
                Assert.Equal("today", ValueText(rows[0], "content"));
            }
        }

        private static List<Dictionary<string, object>> PayloadRows(string payloadJson)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var root = (Dictionary<string, object>)serializer.DeserializeObject(payloadJson);
            var rawRows = (object[])root["rows"];
            var result = new List<Dictionary<string, object>>();
            foreach (var raw in rawRows)
            {
                result.Add((Dictionary<string, object>)raw);
            }
            return result;
        }

        private static string ValueText(Dictionary<string, object> row, string column)
        {
            var values = (Dictionary<string, object>)row["values"];
            var typed = (Dictionary<string, object>)values[column];
            return Convert.ToString(typed["v"]);
        }
    }
}
