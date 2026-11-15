using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace MannyConnect.Core.Security;

public class DecryptionException : Exception
{
    public DecryptionException(string message, Exception? inner = null) : base(message, inner) { }
}

public interface ICryptoProvider
{
    string Engine { get; }
    string Mode { get; }
    int KdfIterations { get; }
    string Encrypt(string plainText, string password);
    string Decrypt(string cipherTextBase64, string password);
}

/// <summary>
/// Byte-for-byte compatible with mRemoteNG's AeadCryptographyProvider:
/// PBKDF2-HMAC-SHA1 (BouncyCastle Pkcs5S2) → 256-bit key, 128-bit random salt used as associated data,
/// 128-bit nonce (88-bit for CCM), 128-bit tag.
/// Output = Base64( salt ‖ nonce ‖ ciphertext ‖ tag ).
/// </summary>
public sealed class AeadCryptoProvider : ICryptoProvider
{
    private const int KeyBits = 256;
    private const int MacBits = 128;
    private const int SaltBytes = 16;
    private readonly SecureRandom _random = new();

    public AeadCryptoProvider(string engine = "AES", string mode = "GCM", int kdfIterations = 1000)
    {
        Engine = NormaliseEngine(engine);
        Mode = NormaliseMode(mode);
        KdfIterations = kdfIterations < 1000 ? 1000 : kdfIterations;
    }

    public string Engine { get; }
    public string Mode { get; }
    public int KdfIterations { get; }

    private int NonceBytes => Mode == "CCM" ? 11 : 16;

    private static string NormaliseEngine(string? e) => (e ?? "").Trim().ToUpperInvariant() switch
    {
        "TWOFISH" => "Twofish",
        "SERPENT" => "Serpent",
        _ => "AES",
    };

    private static string NormaliseMode(string? m) => (m ?? "").Trim().ToUpperInvariant() switch
    {
        "CCM" => "CCM",
        "EAX" => "EAX",
        _ => "GCM",
    };

    private IAeadBlockCipher CreateCipher()
    {
        IBlockCipher engine = Engine switch
        {
            "Twofish" => new TwofishEngine(),
            "Serpent" => new SerpentEngine(),
            _ => new AesEngine(),
        };
        return Mode switch
        {
            "CCM" => new CcmBlockCipher(engine),
            "EAX" => new EaxBlockCipher(engine),
            _ => new GcmBlockCipher(engine),
        };
    }

    private byte[] DeriveKey(string password, byte[] salt)
    {
        // PBKDF2-HMAC-SHA1 exactly as BouncyCastle's Pkcs5S2ParametersGenerator in mRemoteNG
        // (password bytes = PKCS#5 conversion of each char), using .NET's native, much faster implementation.
        var passwordBytes = PbeParametersGenerator.Pkcs5PasswordToBytes(password.ToCharArray());
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, KdfIterations, HashAlgorithmName.SHA1, KeyBits / 8);
        }
        finally
        {
            Array.Clear(passwordBytes);
        }
    }

    public string Encrypt(string plainText, string password)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("A password is required.", nameof(password));

        var salt = new byte[SaltBytes];
        _random.NextBytes(salt);
        var nonce = new byte[NonceBytes];
        _random.NextBytes(nonce);
        var key = DeriveKey(password, salt);

        var cipher = CreateCipher();
        cipher.Init(true, new AeadParameters(new KeyParameter(key), MacBits, nonce, salt));
        var input = Encoding.UTF8.GetBytes(plainText);
        var output = new byte[cipher.GetOutputSize(input.Length)];
        var len = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        cipher.DoFinal(output, len);

        var result = new byte[salt.Length + nonce.Length + output.Length];
        Buffer.BlockCopy(salt, 0, result, 0, salt.Length);
        Buffer.BlockCopy(nonce, 0, result, salt.Length, nonce.Length);
        Buffer.BlockCopy(output, 0, result, salt.Length + nonce.Length, output.Length);
        return Convert.ToBase64String(result);
    }

    public string Decrypt(string cipherTextBase64, string password)
    {
        if (string.IsNullOrWhiteSpace(cipherTextBase64)) return "";
        byte[] data;
        try { data = Convert.FromBase64String(cipherTextBase64.Trim()); }
        catch (FormatException ex) { throw new DecryptionException("Value is not valid Base64.", ex); }

        if (data.Length < SaltBytes + NonceBytes + MacBits / 8)
            throw new DecryptionException("Encrypted value is too short.");

        var salt = data.AsSpan(0, SaltBytes).ToArray();
        var nonce = data.AsSpan(SaltBytes, NonceBytes).ToArray();
        var body = data.AsSpan(SaltBytes + NonceBytes).ToArray();
        var key = DeriveKey(password, salt);

        var cipher = CreateCipher();
        cipher.Init(false, new AeadParameters(new KeyParameter(key), MacBits, nonce, salt));
        var output = new byte[cipher.GetOutputSize(body.Length)];
        try
        {
            var len = cipher.ProcessBytes(body, 0, body.Length, output, 0);
            len += cipher.DoFinal(output, len);
            return Encoding.UTF8.GetString(output, 0, len);
        }
        catch (InvalidCipherTextException ex)
        {
            throw new DecryptionException("Decryption failed: wrong password or corrupted data.", ex);
        }
    }
}

/// <summary>
/// mRemoteNG's pre-2.6 format: AES-128-CBC, key = MD5(UTF-8 password), random IV prepended.
/// Supported for reading old files; new files are always written with AES-GCM.
/// </summary>
public sealed class LegacyRijndaelCryptoProvider : ICryptoProvider
{
    public string Engine => "Rijndael";
    public string Mode => "CBC";
    public int KdfIterations => 0;

    public string Encrypt(string plainText, string password)
    {
        if (string.IsNullOrEmpty(plainText) || string.IsNullOrEmpty(password)) return plainText;
        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Encoding.UTF8.GetBytes(password));
        aes.GenerateIV();
        using var ms = new MemoryStream();
        ms.Write(aes.IV);
        using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
        {
            var bytes = Encoding.UTF8.GetBytes(plainText);
            cs.Write(bytes);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    public string Decrypt(string cipherTextBase64, string password)
    {
        if (string.IsNullOrEmpty(cipherTextBase64) || string.IsNullOrEmpty(password)) return cipherTextBase64;
        try
        {
            var data = Convert.FromBase64String(cipherTextBase64.Trim());
            using var aes = Aes.Create();
            aes.Key = MD5.HashData(Encoding.UTF8.GetBytes(password));
            aes.IV = data.AsSpan(0, 16).ToArray();
            var plain = aes.DecryptCbc(data.AsSpan(16), aes.IV);
            var text = Encoding.UTF8.GetString(plain);
            return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        }
        catch (Exception ex)
        {
            throw new DecryptionException("Decryption failed: wrong password or corrupted data.", ex);
        }
    }
}
