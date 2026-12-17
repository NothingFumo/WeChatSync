using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WeChatSync;
using WeChatSync.Tests.TestSupport;
using Xunit;

namespace WeChatSync.Tests
{
    public class UploadModuleTests
    {
        [Fact]
        public void SmallFiles_ArePackedIntoOneBatch_AndCheckpointSkipsRepeat()
        {
            using (var fixture = new UploadTempFixture())
            using (var transport = new InMemoryFileUploadTransport())
            using (var module = new UploadModule(fixture.Config(), transport, new SyncGate()))
            {
                module.Start();
                var a = fixture.CreateFile("a.txt", 2);
                var b = fixture.CreateFile("b.txt", 3);
                module.Enqueue(a);
                module.Enqueue(b);

                WaitUntil(() => transport.BatchCount == 1, 5000);
                Assert.Equal(2, transport.SnapshotBatch()[0].ItemCount);
                Assert.Equal(0, transport.WholeCount);
                WaitUntil(() => module.PendingCount == 0, 4000);
                Thread.Sleep(100);

                module.Enqueue(a);
                module.Enqueue(b);
                Assert.Equal(0, module.PendingCount);
                Thread.Sleep(100);
                Assert.Equal(1, transport.BatchCount);
            }
        }

        [Fact]
        public void LargeFile_UsesConfiguredChunking_AndAlwaysResendsLastChunk()
        {
            using (var fixture = new UploadTempFixture())
            using (var transport = new InMemoryFileUploadTransport())
            using (var module = new UploadModule(fixture.Config(), transport, new SyncGate()))
            {
                transport.ReceivedChunks = new HashSet<int> { 0, 2 };
                module.Start();
                var item = fixture.CreateFile("video.bin", 20);
                module.Enqueue(item);

                WaitUntil(() => transport.ChunkCount == 3, 5000);
                var chunks = transport.SnapshotChunks();
                Assert.Equal(new[] { 1, 3, 4 }, chunks.Select(c => c.ChunkIndex).ToArray());
                Assert.All(chunks, c => Assert.Equal(5, c.ChunkTotal));
                Assert.All(chunks, c => Assert.Equal(4, c.ChunkLength));
                Assert.Equal(0, transport.WholeCount);
                Assert.Equal(0, transport.BatchCount);
                WaitUntil(() => module.PendingCount == 0, 4000);
                Thread.Sleep(100);

                module.Enqueue(item);
                Assert.Equal(0, module.PendingCount);
                Thread.Sleep(100);
                Assert.Equal(3, transport.ChunkCount);
            }
        }

        [Fact]
        public void KeyFile_AlwaysUsesSingleChannel_EvenWhenSmall()
        {
            using (var fixture = new UploadTempFixture())
            using (var transport = new InMemoryFileUploadTransport())
            using (var module = new UploadModule(fixture.Config(), transport, new SyncGate()))
            {
                module.Start();
                var key = fixture.CreateFile("version.txt", 2, 1, "key");
                key.RelativePath = "keys/wxid_test/version.txt";
                module.Enqueue(key);

                WaitUntil(() => transport.WholeCount == 1, 5000);
                Assert.Equal(0, transport.BatchCount);
                Assert.Equal("keys/wxid_test/version.txt", transport.SnapshotWhole()[0].RelativePath);
            }
        }

        [Fact]
        public void FailedWholeUpload_Retries_AndCheckpointsOnlyAfterSuccess()
        {
            using (var fixture = new UploadTempFixture())
            using (var transport = new InMemoryFileUploadTransport())
            using (var module = new UploadModule(fixture.Config(), transport, new SyncGate()))
            {
                var attempts = 0;
                transport.WholeHandler = (item, sha) =>
                {
                    Interlocked.Increment(ref attempts);
                    return attempts >= 3;
                };
                module.Start();
                var item = fixture.CreateFile("retry.txt", 2, 1, "key");
                module.Enqueue(item);

                WaitUntil(() => transport.WholeCount >= 3, 5000);
                WaitUntil(() => module.PendingCount == 0, 4000);
                Thread.Sleep(100);

                module.Enqueue(item);
                Assert.Equal(0, module.PendingCount);
            }
        }

        [Fact]
        public void InFlightFileChange_IsCoalescedIntoOneRerun()
        {
            using (var fixture = new UploadTempFixture())
            using (var transport = new InMemoryFileUploadTransport())
            using (var module = new UploadModule(fixture.Config(), transport, new SyncGate()))
            {
                var release = new ManualResetEventSlim(false);
                var blockFirst = true;
                transport.WholeHandler = (item, sha) =>
                {
                    if (blockFirst)
                    {
                        blockFirst = false;
                        Assert.True(release.Wait(5000));
                    }
                    return true;
                };
                module.Start();
                var first = fixture.CreateFile("changing.txt", 8, 1);
                module.Enqueue(first);
                WaitUntil(() => transport.WholeCount == 1, 5000);

                var second = fixture.Refresh(first, 8, 2);
                module.Enqueue(second);
                module.Enqueue(fixture.Refresh(first, 8, 3));
                release.Set();

                WaitUntil(() => transport.WholeCount == 2, 5000);
                Thread.Sleep(150);
                Assert.Equal(2, transport.WholeCount);
            }
        }

        private static void WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                Thread.Sleep(10);
            }
            Assert.True(condition(), "等待条件超时");
        }
    }
}
