using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 保存到本机的数据库 key 记录。EncryptedDbPassword 是 DPAPI 保护后的 payload，
    /// 只能由当前 Windows 用户在本机解密，不能写入日志或上传到服务端。
    /// </summary>
    public sealed class DatabaseSecretRecord
    {
        public string AccountId { get; set; }
        public string EncryptedDbPassword { get; set; }
        public string PasswordHash { get; set; }
        public string CreatedAt { get; set; }
        public string LastVerifiedAt { get; set; }
        public string Source { get; set; }
    }

    /// <summary>
    /// Windows DPAPI 本地密钥存储。它只负责“保存和读取当前用户可解密的数据库 key”，
    /// 不负责主动获取 key，也不把明文暴露到日志。
    /// </summary>
    public sealed class DatabaseSecretStore
    {
        private const string SourceName = "wechat-decrypt-rs-reference";
        private readonly string _secretDirectory;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();

        public DatabaseSecretStore(string secretDirectory)
        {
            if (string.IsNullOrWhiteSpace(secretDirectory))
            {
                throw new ArgumentException("Secret directory is required.", "secretDirectory");
            }

            _secretDirectory = secretDirectory;
        }

        /// <summary>
        /// 保存已通过 WCDB 验证的数据库 key。这里先用 DPAPI 加密，再写 JSON 记录；
        /// JSON 中的 hash 仅用于短标识和排查，不可用于还原密码。
        /// </summary>
        public DatabaseSecretRecord Save(string accountId, string password)
        {
            if (string.IsNullOrWhiteSpace(accountId)) throw new ArgumentException("Account id is required.", "accountId");
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password is required.", "password");

            var existing = LoadRecord(accountId);
            var now = DateTime.UtcNow.ToString("o");
            var record = new DatabaseSecretRecord
            {
                AccountId = accountId.Trim(),
                EncryptedDbPassword = ProtectToBase64(password.Trim()),
                PasswordHash = ShortHash(password.Trim()),
                CreatedAt = existing == null || string.IsNullOrWhiteSpace(existing.CreatedAt) ? now : existing.CreatedAt,
                LastVerifiedAt = now,
                Source = SourceName
            };

            Directory.CreateDirectory(_secretDirectory);
            WriteRecordAtomic(GetRecordPath(accountId), record);
            return record;
        }

        /// <summary>
        /// 读取并解密已保存的 key。DPAPI 解密失败通常代表用户或机器不一致，
        /// 调用方应把该账号视为“已保存但不可用”，而不是静默继续使用。
        /// </summary>
        public bool TryLoadPassword(string accountId, out string password, out DatabaseSecretRecord record, out string error)
        {
            password = null;
            error = null;
            record = LoadRecord(accountId);
            if (record == null)
            {
                return false;
            }

            try
            {
                password = UnprotectFromBase64(record.EncryptedDbPassword);
                return !string.IsNullOrWhiteSpace(password);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                password = null;
                return false;
            }
        }

        public DatabaseSecretRecord LoadRecord(string accountId)
        {
            var path = GetRecordPath(accountId);
            if (!File.Exists(path)) return null;

            try
            {
                return _serializer.Deserialize<DatabaseSecretRecord>(File.ReadAllText(path, Encoding.UTF8));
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
                // 标记失败不影响主流程；调用方会继续把该 key 当作不可用处理。
            }
        }

        private string GetRecordPath(string accountId)
        {
            return Path.Combine(_secretDirectory, SanitizeFileName(accountId) + ".json");
        }

        private void WriteRecordAtomic(string path, DatabaseSecretRecord record)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, _serializer.Serialize(record), Encoding.UTF8);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tempPath, path);
        }

        private static string ProtectToBase64(string password)
        {
            // DPAPI 绑定当前 Windows 用户，适合本机个人同步场景；payload 不应被服务端或前端读取。
            var protectedBytes = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(password),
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

        private static string ShortHash(string password)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(password ?? string.Empty));
                return BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty).ToLowerInvariant();
            }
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
