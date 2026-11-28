using System.Text;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;

namespace PhraseX.Serverless.Data;

/// <summary>Encrypts Instagram credentials bound to their account identity.</summary>
public sealed class TokenProtector(IAmazonKeyManagementService kms, string keyId)
{
    private static Dictionary<string, string> Context(string accountId) => new()
    {
        ["Application"] = "PhraseX", ["Purpose"] = "InstagramCredential", ["AccountId"] = accountId
    };

    public async Task<byte[]> EncryptAsync(string accountId, string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Account ID and credential are required.");
        var bytes = Encoding.UTF8.GetBytes(token);
        try
        {
            using var plaintext = new MemoryStream(bytes, writable: false);
            var response = await kms.EncryptAsync(new EncryptRequest { KeyId = keyId, Plaintext = plaintext, EncryptionContext = Context(accountId) }, ct);
            using var ciphertext = response.CiphertextBlob;
            return ciphertext.ToArray();
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<string> DecryptAsync(string accountId, byte[] encryptedToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accountId) || encryptedToken.Length == 0)
            throw new ArgumentException("Account ID and encrypted credential are required.");
        using var ciphertext = new MemoryStream(encryptedToken, writable: false);
        var response = await kms.DecryptAsync(new DecryptRequest { KeyId = keyId, CiphertextBlob = ciphertext, EncryptionContext = Context(accountId) }, ct);
        using var plaintext = response.Plaintext;
        var bytes = plaintext.ToArray();
        try { return Encoding.UTF8.GetString(bytes); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
}
