using System.Collections.Generic;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 密钥提取 adapter seam：生产实现封装 WeChatKeyExtractor，测试注入 fake；
    /// 让 KeyStore 的刷新/失效循环可经 interface 测试。
    /// </summary>
    public interface IKeyExtractor
    {
        bool IsWeixinRunning();
        List<WeChatKeyResult> ExtractAll();
    }

    internal sealed class WeChatKeyExtractorAdapter : IKeyExtractor
    {
        public bool IsWeixinRunning()
        {
            return WeChatKeyExtractor.IsWeixinRunning();
        }

        public List<WeChatKeyResult> ExtractAll()
        {
            return WeChatKeyExtractor.ExtractAll();
        }
    }
}
