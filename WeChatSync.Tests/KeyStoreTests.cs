using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using WeChatSync.KeyChain;
using Xunit;

namespace WeChatSync.Tests
{
    public class KeyStoreTests
    {
        [Fact]
        public void KeyChanged_firesWhenDbKeyFirstAppearsOrChanges()
        {
            var root = CreateRootWithAccount();
            try
            {
                var config = ConfigFor(root);
                var extractor = new FakeKeyExtractor();
                using (var store = new KeyStore(config, extractor))
                {
                    var events = new List<WeChatKeyResult>();
                    var gate = new object();
                    store.KeyChanged += (sender, key) =>
                    {
                        lock (gate)
                        {
                            events.Add(key);
                        }
                    };

                    store.Start();
                    Assert.True(WaitUntil(() => extractor.RunningCalls >= 2));
                    extractor.SetResults(Key("wxid_test", "key-one"));
                    extractor.Running = true;
                    Assert.True(WaitUntil(() => store.GetKey("wxid_test") != null));
                    Assert.True(WaitUntil(() => EventCount(events, gate) >= 1));

                    extractor.SetResults(Key("wxid_test", "key-two"));
                    store.InvalidateKey("wxid_test");
                    Assert.True(WaitUntil(() =>
                    {
                        var current = store.GetKey("wxid_test");
                        return current != null && current.DbKey == "key-two";
                    }));
                    Assert.True(WaitUntil(() => EventCount(events, gate) >= 2));
                    lock (gate)
                    {
                        Assert.Equal(new[] { "key-one", "key-two" }, events.Select(item => item.DbKey).ToArray());
                    }
                }
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Fact]
        public void InvalidateAndReextractSameKey_doesNotRaiseKeyChangedAgain()
        {
            var root = CreateRootWithAccount();
            try
            {
                var config = ConfigFor(root);
                var extractor = new FakeKeyExtractor { Running = true };
                extractor.SetResults(Key("wxid_test", "key-one"));
                using (var store = new KeyStore(config, extractor))
                {
                    var events = new List<WeChatKeyResult>();
                    var gate = new object();
                    store.KeyChanged += (sender, key) =>
                    {
                        lock (gate)
                        {
                            events.Add(key);
                        }
                    };

                    store.Start();
                    Assert.True(WaitUntil(() => store.GetKey("wxid_test") != null));
                    Assert.True(WaitUntil(() => EventCount(events, gate) >= 1));

                    extractor.SetResults(Key("wxid_test", "key-one"));
                    store.InvalidateKey("wxid_test");
                    Assert.True(WaitUntil(() => extractor.ExtractCalls >= 2 && store.GetKey("wxid_test") != null));
                    Thread.Sleep(120);

                    lock (gate)
                    {
                        Assert.Single(events);
                    }
                }
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        private static SyncConfig ConfigFor(string root)
        {
            return new SyncConfig
            {
                RootSearchPath = root,
                StateDirectory = Path.Combine(root, "state"),
                KeyRefreshInterval = TimeSpan.FromMilliseconds(10),
            };
        }

        private static string CreateRootWithAccount()
        {
            var root = Path.Combine(Path.GetTempPath(), "wcs-keystore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "wxid_test"));
            return root;
        }

        private static WeChatKeyResult Key(string wxid, string dbKey)
        {
            return new WeChatKeyResult
            {
                WxId = wxid,
                DbKey = dbKey,
                ExtractedAtUtc = DateTime.UtcNow,
            };
        }

        private static int EventCount(List<WeChatKeyResult> events, object gate)
        {
            lock (gate)
            {
                return events.Count;
            }
        }

        private static bool WaitUntil(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private sealed class FakeKeyExtractor : IKeyExtractor
        {
            private readonly object _root = new object();
            private List<WeChatKeyResult> _results = new List<WeChatKeyResult>();
            private bool _running;
            private int _runningCalls;
            private int _extractCalls;

            public bool Running
            {
                get { lock (_root) return _running; }
                set { lock (_root) _running = value; }
            }

            public int RunningCalls
            {
                get { lock (_root) return _runningCalls; }
            }

            public int ExtractCalls
            {
                get { lock (_root) return _extractCalls; }
            }

            public void SetResults(params WeChatKeyResult[] results)
            {
                lock (_root)
                {
                    _results = new List<WeChatKeyResult>(results);
                }
            }

            public bool IsWeixinRunning()
            {
                lock (_root)
                {
                    _runningCalls++;
                    return _running;
                }
            }

            public List<WeChatKeyResult> ExtractAll()
            {
                lock (_root)
                {
                    _extractCalls++;
                    return new List<WeChatKeyResult>(_results);
                }
            }
        }
    }
}
