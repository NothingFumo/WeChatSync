using System;
using System.IO;
using WeChatSync;
using Xunit;

namespace WeChatSync.Tests
{
    public class SyncCheckpointStoreTests
    {
        [Fact]
        public void MarkUploaded_PersistsActiveCheckpoint_AndReloads()
        {
            var dir = Path.Combine(Path.GetTempPath(), "wcs-tests-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(dir, "sync-checkpoint.txt");
            var mtime = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            try
            {
                using (var store = new SyncCheckpointStore(path))
                {
                    store.MarkUploaded("wxid_test/msg/a.dat", 1234, mtime);
                }

                using (var reloaded = new SyncCheckpointStore(path))
                {
                    Assert.True(reloaded.IsUpToDate("wxid_test/msg/a.dat", 1234, mtime));
                    Assert.False(reloaded.IsUpToDate("wxid_test/msg/a.dat", 1235, mtime));
                    Assert.False(reloaded.IsUpToDate("wxid_test/msg/b.dat", 1234, mtime));
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
