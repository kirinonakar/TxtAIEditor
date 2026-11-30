using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace TxtAIEditor.Core.Services
{
    public sealed class SecureNoteEncryptionService
    {
        public const string Version = "SECURE_NOTE_V2";
        private const string LegacyVersion = "SECURE_NOTE_V1";
        private const string Kdf = "Argon2id";
        private const string LegacyKdf = "PBKDF2WithHmacSHA256";
        private const string Cipher = "AES-256-GCM";
        private const int KeySizeBytes = 32;
        private const int SaltSizeBytes = 16;
        private const int IvSizeBytes = 12;
        private const int TagSizeBytes = 16;
        private const int Argon2Version = 0x13;
        private const int Argon2Iterations = 3;
        private const int Argon2MemoryKiB = 64 * 1024;
        private const int Argon2Parallelism = 4;
        private const int FileReadMaxAttempts = 8;
        private static readonly object Argon2Lock = new();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public async Task<bool> IsSecureNoteFileAsync(string filePath)
        {
            try
            {
                using var stream = await OpenReadWithRetryAsync(filePath);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
                string? firstLine = await reader.ReadLineAsync();
                firstLine = firstLine?.TrimStart('\uFEFF');
                return firstLine is LegacyVersion or Version;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
        }

        public async Task<string> DecryptFileAsync(string filePath, string password)
        {
            string encryptedText = await ReadAllTextWithRetryAsync(filePath).ConfigureAwait(false);
            return await Task.Run(() => DecryptText(encryptedText, password)).ConfigureAwait(false);
        }

        public string DecryptText(string encryptedText, string password)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNotePasswordRequired", "Enter a password."));
            }

            int headerEnd = encryptedText.AsSpan().IndexOfAny('\r', '\n');
            string? version = headerEnd >= 0 ? encryptedText[..headerEnd].TrimStart('\uFEFF') : null;
            if (version is not (LegacyVersion or Version))
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteUnsupportedFormat", "Unsupported encrypted file format."));
            }

            SecureNotePayload? payload = JsonSerializer.Deserialize<SecureNotePayload>(
                encryptedText[(headerEnd + 1)..].TrimStart());
            if (payload == null ||
                !string.Equals(payload.Version, version, StringComparison.Ordinal) ||
                !string.Equals(payload.Kdf, version == LegacyVersion ? LegacyKdf : Kdf, StringComparison.Ordinal) ||
                !string.Equals(payload.Cipher, Cipher, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteUnsupportedFormat", "Unsupported encrypted file format."));
            }

            byte[] salt = Convert.FromBase64String(payload.Salt);
            byte[] iv = Convert.FromBase64String(payload.Iv);
            byte[] encrypted = Convert.FromBase64String(payload.Ciphertext);
            if (salt.Length != SaltSizeBytes || iv.Length != IvSizeBytes || encrypted.Length < TagSizeBytes)
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteCorruptFile", "The encrypted file is damaged or unsupported."));
            }

            byte[] ciphertext = encrypted[..^TagSizeBytes];
            byte[] tag = encrypted[^TagSizeBytes..];
            byte[] plaintext = new byte[ciphertext.Length];
            byte[] key = version == LegacyVersion
                ? DeriveLegacyKey(password, salt, payload.Iterations)
                : DeriveV2Key(password, salt, payload);

            try
            {
                using var aes = new AesGcm(key, TagSizeBytes);
                aes.Decrypt(iv, ciphertext, tag, plaintext);
                return Encoding.UTF8.GetString(plaintext);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteDecryptFailed", "The password is incorrect or the file cannot be decrypted."), ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        public async Task SaveEncryptedTextFileAsync(string filePath, string plainText, string password)
        {
            string encryptedText = await Task.Run(() => EncryptText(plainText, password)).ConfigureAwait(false);

            try
            {
                await TextFileWriter.SaveAsync(filePath, new[] { encryptedText }, string.Empty, Utf8NoBom).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new IOException(string.Format(LocalizedServiceMessages.Get("SecureNoteSaveErrorFormat", "Failed to save the encrypted file: {0}"), ex.Message), ex);
            }
        }

        public string EncryptText(string plainText, string password)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNotePasswordRequired", "Enter a password."));
            }

            byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
            byte[] iv = RandomNumberGenerator.GetBytes(IvSizeBytes);
            byte[] plaintext = Encoding.UTF8.GetBytes(plainText ?? string.Empty);
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[TagSizeBytes];

            byte[] key = DeriveArgon2Key(password, salt);
            try
            {
                using var aes = new AesGcm(key, TagSizeBytes);
                aes.Encrypt(iv, plaintext, ciphertext, tag);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plaintext);
            }

            byte[] combined = new byte[ciphertext.Length + tag.Length];
            Buffer.BlockCopy(ciphertext, 0, combined, 0, ciphertext.Length);
            Buffer.BlockCopy(tag, 0, combined, ciphertext.Length, tag.Length);

            var payload = new SecureNotePayload
            {
                Version = Version,
                Kdf = Kdf,
                Argon2Version = Argon2Version,
                Iterations = Argon2Iterations,
                MemoryKiB = Argon2MemoryKiB,
                Parallelism = Argon2Parallelism,
                Salt = Convert.ToBase64String(salt),
                Cipher = Cipher,
                Iv = Convert.ToBase64String(iv),
                Ciphertext = Convert.ToBase64String(combined)
            };

            string json = JsonSerializer.Serialize(payload);
            return $"{Version}\n{json}";
        }

        private static byte[] DeriveV2Key(string password, byte[] salt, SecureNotePayload payload)
        {
            if (payload.Argon2Version != Argon2Version ||
                payload.Iterations != Argon2Iterations ||
                payload.MemoryKiB != Argon2MemoryKiB ||
                payload.Parallelism != Argon2Parallelism)
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteUnsupportedFormat", "Unsupported encrypted file format."));
            }

            return DeriveArgon2Key(password, salt);
        }

        private static byte[] DeriveArgon2Key(string password, byte[] salt)
        {
            var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Version)
                .WithIterations(Argon2Iterations)
                .WithMemoryAsKB(Argon2MemoryKiB)
                .WithParallelism(Argon2Parallelism)
                .WithSalt(salt)
                .Build();
            byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
            byte[] key = new byte[KeySizeBytes];
            try
            {
                lock (Argon2Lock)
                {
                    var generator = new Argon2BytesGenerator();
                    generator.Init(parameters);
                    generator.GenerateBytes(passwordBytes, key);
                }
                return key;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(passwordBytes);
            }
        }

        private static byte[] DeriveLegacyKey(string password, byte[] salt, int iterations)
        {
            if (iterations <= 0)
            {
                throw new InvalidOperationException(LocalizedServiceMessages.Get("SecureNoteInvalidKdf", "The encrypted file has an invalid KDF iteration count."));
            }

            return Rfc2898DeriveBytes.Pbkdf2(
                password.AsSpan(),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                KeySizeBytes);
        }

        private static async Task<FileStream> OpenReadWithRetryAsync(string filePath)
        {
            for (int attempt = 1; attempt <= FileReadMaxAttempts; attempt++)
            {
                try
                {
                    return new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 64 * 1024,
                        useAsync: true);
                }
                catch (Exception ex) when (IsTransientCloudFileAccessError(ex) && attempt < FileReadMaxAttempts)
                {
                    await Task.Delay(GetRetryDelay(attempt));
                }
            }

            return new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: true);
        }

        private static async Task<string> ReadAllTextWithRetryAsync(string filePath)
        {
            using var stream = await OpenReadWithRetryAsync(filePath);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: false);
            return await reader.ReadToEndAsync();
        }

        private static bool IsTransientCloudFileAccessError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException;
        }

        private static TimeSpan GetRetryDelay(int attempt)
        {
            int milliseconds = Math.Min(1000, 75 * attempt * attempt);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private sealed class SecureNotePayload
        {
            [JsonPropertyName("version")]
            public string Version { get; set; } = string.Empty;

            [JsonPropertyName("kdf")]
            public string Kdf { get; set; } = string.Empty;

            [JsonPropertyName("argon2Version")]
            public int Argon2Version { get; set; }

            [JsonPropertyName("iterations")]
            public int Iterations { get; set; }

            [JsonPropertyName("memoryKiB")]
            public int MemoryKiB { get; set; }

            [JsonPropertyName("parallelism")]
            public int Parallelism { get; set; }

            [JsonPropertyName("salt")]
            public string Salt { get; set; } = string.Empty;

            [JsonPropertyName("cipher")]
            public string Cipher { get; set; } = string.Empty;

            [JsonPropertyName("iv")]
            public string Iv { get; set; } = string.Empty;

            [JsonPropertyName("ciphertext")]
            public string Ciphertext { get; set; } = string.Empty;
        }
    }
}
