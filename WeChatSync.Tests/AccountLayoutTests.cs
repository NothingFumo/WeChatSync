using System;
using System.IO;
using System.Linq;
using Xunit;

namespace WeChatSync.Tests
{
    public class AccountLayoutTests
    {
        [Fact]
        public void Classification_DrivesMirrorAndRowSyncChannels()
        {
            Assert.True(AccountLayout.IsMirrorExcluded("db_storage/message/message_0.db"));
            Assert.True(AccountLayout.IsMirrorExcluded("cache/temp.bin"));
            Assert.False(AccountLayout.IsMirrorExcluded("image/abc.dat"));
            Assert.Equal("key", AccountLayout.InferContentKind("keys/wxid/a.txt"));
            Assert.Equal("media", AccountLayout.InferContentKind("image/abc.dat"));
            Assert.Equal("file", AccountLayout.InferContentKind("db_storage/session/session.db"));

            Assert.True(AccountLayout.IsDatabaseSyncCandidate("db_storage/message/message_0.db"));
            Assert.True(AccountLayout.IsDatabaseSyncCandidate("db_storage/message/message_0.db-wal"));
            Assert.True(AccountLayout.IsDatabaseSyncCandidate("db_storage/session/session.kvdb"));
            Assert.False(AccountLayout.IsDatabaseSyncCandidate("image/abc.dat"));

            Assert.Equal("db_storage/message/message_0.db", AccountLayout.PrimaryPath("db_storage/message/message_0.db-wal"));
            Assert.Equal("db_storage/session/session.db", AccountLayout.PrimaryPath("db_storage\\session\\session.db-shm"));
            Assert.Equal("db_storage/session/session.db", AccountLayout.PrimaryPath("db_storage/session/session.db"));

            Assert.True(AccountLayout.IsMessageDatabase("db_storage/message/message_0.db"));
            Assert.False(AccountLayout.IsMessageDatabase("db_storage/message/message_fts.db"));
            Assert.False(AccountLayout.IsMessageDatabase("db_storage/message/message_0.db-wal"));
            Assert.False(AccountLayout.IsMessageDatabase("db_storage/message/nested/message_1.db"));
            Assert.False(AccountLayout.IsMessageDatabase("db_storage/sns/sns.db"));
        }

        [Fact]
        public void Databases_EnumeratesPrimaryDatabases_AndMessageDatabasesExcludesFtsAndSidecars()
        {
            var root = Path.Combine(Path.GetTempPath(), "wcs-accountlayout-" + Guid.NewGuid().ToString("N"));
            try
            {
                var accountDir = Path.Combine(root, "wxid_test");
                CreateFile(accountDir, "db_storage/message/message_0.db");
                CreateFile(accountDir, "db_storage/message/message_0.db-wal");
                CreateFile(accountDir, "db_storage/message/message_fts.db");
                CreateFile(accountDir, "db_storage/message/note.txt");
                CreateFile(accountDir, "db_storage/sns/sns.db");
                CreateFile(accountDir, "db_storage/contact/contact.db");
                CreateFile(accountDir, "db_storage/session/session.db");
                CreateFile(accountDir, "cache/cache.db");
                CreateFile(accountDir, "image/photo.dat");

                var databases = AccountLayout.Databases(accountDir).ToList();
                Assert.Equal(
                    new[]
                    {
                        "db_storage/contact/contact.db",
                        "db_storage/message/message_0.db",
                        "db_storage/message/message_fts.db",
                        "db_storage/session/session.db",
                        "db_storage/sns/sns.db",
                    },
                    databases.Select(item => item.RelativePath).ToArray());
                Assert.All(databases, item => Assert.True(File.Exists(item.SourcePath)));
                Assert.Equal(
                    new[] { "db_storage/message/message_0.db" },
                    databases.Where(item => item.IsMessageDatabase).Select(item => item.RelativePath).ToArray());

                var messageDatabases = AccountLayout.MessageDatabases(accountDir).ToList();
                Assert.Single(messageDatabases);
                Assert.Equal("db_storage/message/message_0.db", messageDatabases[0].RelativePath);
                Assert.Equal(Path.Combine(accountDir, "db_storage", "message", "message_0.db"), messageDatabases[0].SourcePath);
                Assert.True(messageDatabases[0].IsMessageDatabase);
                Assert.True(AccountLayout.HasMessageDatabaseDirectory(accountDir));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void ResolveDatabaseFile_CoalescesSidecarToPrimary()
        {
            var root = Path.Combine(Path.GetTempPath(), "wcs-accountlayout-" + Guid.NewGuid().ToString("N"));
            try
            {
                var accountDir = Path.Combine(root, "wxid_test");
                CreateFile(accountDir, "db_storage/message/message_0.db-wal");
                var sidecar = Path.Combine(accountDir, "db_storage", "message", "message_0.db-wal");

                var resolved = AccountLayout.ResolveDatabaseFile("db_storage/message/message_0.db-wal", sidecar);

                Assert.Equal("db_storage/message/message_0.db", resolved.RelativePath);
                Assert.Equal(Path.Combine(accountDir, "db_storage", "message", "message_0.db"), resolved.SourcePath);
                Assert.True(resolved.IsMessageDatabase);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void FindAccountDirectory_AndFindSessionDb_ResolveLayout()
        {
            var root = Path.Combine(Path.GetTempPath(), "wcs-accountlayout-" + Guid.NewGuid().ToString("N"));
            try
            {
                var accountDir = Path.Combine(root, "wxid_test");
                CreateFile(accountDir, "db_storage/session/session.db");

                Assert.Equal(
                    Path.GetFullPath(accountDir).TrimEnd('\\', '/'),
                    Path.GetFullPath(AccountLayout.FindAccountDirectory(root, "wxid_test")).TrimEnd('\\', '/'));
                Assert.Equal(
                    Path.Combine(accountDir, "db_storage", "session", "session.db"),
                    AccountLayout.FindSessionDb(accountDir));
                Assert.Equal(
                    Path.Combine(accountDir, "db_storage", "sns", "sns.db"),
                    AccountLayout.SnsDatabasePath(accountDir));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        private static void CreateFile(string accountDirectory, string relativePath)
        {
            var path = Path.Combine(accountDirectory, relativePath.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "");
        }
    }
}
