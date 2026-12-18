using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
namespace SqlDeploy.Api.Services {
  public class CryptoService {
    private readonly byte[] _key;
    internal CryptoService(byte[] key){if(key.Length!=32)throw new ArgumentException("A recovery key must contain 32 bytes.");_key=key.ToArray();}
    internal byte[] ExportForRecovery()=>_key.ToArray();
    public CryptoService(IConfiguration cfg) {
      var envVar = cfg["Crypto:KeyEnvVar"] ?? "SQLDEPLOY_ENCRYPTION_KEY";
      var b64 = Environment.GetEnvironmentVariable(envVar);
      // A silently-generated random key used to be the fallback here. That
      // key lives only in this process's memory, so every target encrypted
      // under it becomes permanently undecryptable the moment the API
      // restarts, with no error until the next deploy attempt. Refusing to
      // start is the only safe behavior for a key this consequential.
      if (string.IsNullOrWhiteSpace(b64))
        throw new InvalidOperationException(
          $"Environment variable '{envVar}' is not set. It must hold a base64-encoded 32-byte " +
          "AES-256-GCM key used to encrypt/decrypt stored target connection strings. Generate one " +
          "with `openssl rand -base64 32` and set it before starting the API.");
      _key = Convert.FromBase64String(b64);
      if (_key.Length != 32) throw new InvalidOperationException($"'{envVar}' must decode to exactly 32 bytes (AES-256); got {_key.Length}.");
    }
    public string Encrypt(string plaintext) {
      using var aes = new AesGcm(_key, 16);
      var nonce = new byte[12]; RandomNumberGenerator.Fill(nonce);
      var pt = Encoding.UTF8.GetBytes(plaintext);
      var ct = new byte[pt.Length]; var tag = new byte[16];
      aes.Encrypt(nonce, pt, ct, tag);
      return "v1:" + Convert.ToBase64String(nonce.Concat(tag).Concat(ct).ToArray());
    }
    public string Decrypt(string blob) {
      try {
      var all = Convert.FromBase64String(blob.StartsWith("v1:", StringComparison.Ordinal) ? blob[3..] : blob);
        if (all.Length < 28) throw new FormatException("Ciphertext too short.");
        var nonce = all[..12]; var tag = all[12..28]; var ct = all[28..];
      using var aes = new AesGcm(_key, 16);
        var pt = new byte[ct.Length]; aes.Decrypt(nonce, ct, tag, pt);
        return Encoding.UTF8.GetString(pt);
      }
      // Covers an empty/blank blob (e.g. a row whose secret was never set,
      // such as a pre-migration record left with its default value) as well
      // as genuinely corrupted ciphertext. Distinct from other exceptions so
      // callers can tell "this secret must be re-entered" apart from a
      // transient failure worth retrying.
      catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException or CryptographicException) {
        throw new SecretDecryptionException("Stored secret is missing or cannot be decrypted; it must be re-entered.", ex);
      }
    }
  }

  public sealed class SecretDecryptionException(string message, Exception inner) : InvalidOperationException(message, inner);
}
