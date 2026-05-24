using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 保存到本机的图片密钥记录。XOR/AES 都用 DPAPI 保护，避免普通 JSON 文件直接泄露可复用密钥。
    /// </summary>
    public sealed class ImageSecretRecord
    {
        public string AccountId { get; set; }
        public string EncryptedXorKey { get; set; }
        public string EncryptedAesKey { get; set; }
        public string CacheDir { get; set; }
        public string CreatedAt { get; set; }
        public string LastVerifiedAt { get; set; }
        public string Source { get; set; }
    }

    public sealed class ImageSecretValue
    {
        public string AccountId { get; set; }
        public int XorKey { get; set; }
        public string AesKey { get; set; }
        public string CacheDir { get; set; }
    }

    /// <summary>
    /// 图片 AES/XOR 密钥的 DPAPI 本地存储。这里只保存当前 Windows 用户可解密的本机记录，
    /// 不上传服务端，也不返回给前端。
    /// </summary>
    public sealed class ImageSecretStore
    {
        private const string SourceName = "image-key-memory-scan";
        private readonly string _secretDirectory;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();

        public ImageSecretStore(string secretDirectory)
        {
            if (string.IsNullOrWhiteSpace(secretDirectory))
            {
                throw new ArgumentException("Secret directory is required.", "secretDirectory");
            }

            _secretDirectory = secretDirectory;
        }

        public ImageSecretRecord Save(string accountId, int xorKey, string aesKey, string cacheDir)
        {
            if (string.IsNullOrWhiteSpace(accountId)) throw new ArgumentException("Account id is required.", "accountId");
            if (string.IsNullOrWhiteSpace(aesKey)) throw new ArgumentException("AES key is required.", "aesKey");

            var existing = LoadRecord(accountId);
            var now = DateTime.UtcNow.ToString("o");
            var record = new ImageSecretRecord
            {
                AccountId = accountId.Trim(),
                EncryptedXorKey = ProtectToBase64(xorKey.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                EncryptedAesKey = ProtectToBase64(aesKey.Trim()),
                CacheDir = cacheDir ?? string.Empty,
                CreatedAt = existing == null || string.IsNullOrWhiteSpace(existing.CreatedAt) ? now : existing.CreatedAt,
                LastVerifiedAt = now,
                Source = SourceName
            };

            Directory.CreateDirectory(_secretDirectory);
            WriteRecordAtomic(GetRecordPath(accountId), record);
            return record;
        }

        public bool TryLoad(string accountId, out ImageSecretValue value, out ImageSecretRecord record, out string error)
        {
            value = null;
            error = null;
            record = LoadRecord(accountId);
            if (record == null) return false;

            try
            {
                var xorText = UnprotectFromBase64(record.EncryptedXorKey);
                var aesKey = UnprotectFromBase64(record.EncryptedAesKey);
                int xorKey;
                if (!int.TryParse(xorText, out xorKey) || string.IsNullOrWhiteSpace(aesKey))
                {
                    return false;
                }

                value = new ImageSecretValue
                {
                    AccountId = record.AccountId,
                    XorKey = xorKey,
                    AesKey = aesKey,
                    CacheDir = record.CacheDir
                };
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public ImageSecretRecord LoadRecord(string accountId)
        {
            var path = GetRecordPath(accountId);
            if (!File.Exists(path)) return null;

            try
            {
                return _serializer.Deserialize<ImageSecretRecord>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        public void MarkVerified(string accountId)
        {
            var record = LoadRecord(accountId);
            if (record == null) return;
            record.LastVerifiedAt = DateTime.UtcNow.ToString("o");
            WriteRecordAtomic(GetRecordPath(accountId), record);
        }

        public void MarkInvalid(string accountId)
        {
            var path = GetRecordPath(accountId);
            if (!File.Exists(path)) return;

            var invalidPath = path + ".invalid";
            try
            {
                if (File.Exists(invalidPath)) File.Delete(invalidPath);
                File.Move(path, invalidPath);
            }
            catch
            {
                // 标记失败不影响主流程；下一轮扫描仍会按运行期状态决定是否继续。
            }
        }

        private string GetRecordPath(string accountId)
        {
            return Path.Combine(_secretDirectory, SanitizeFileName(accountId) + ".json");
        }

        private void WriteRecordAtomic(string path, ImageSecretRecord record)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, _serializer.Serialize(record), Encoding.UTF8);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tempPath, path);
        }

        private static string ProtectToBase64(string value)
        {
            var protectedBytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(value ?? string.Empty),
                null,
                DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(protectedBytes);
        }

        private static string UnprotectFromBase64(string encrypted)
        {
            if (string.IsNullOrWhiteSpace(encrypted)) return null;
            var protectedBytes = Convert.FromBase64String(encrypted);
            var plain = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }

        private static string SanitizeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value.Trim())
            {
                builder.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.' ? ch : '_');
            }
            return builder.ToString();
        }
    }
}
