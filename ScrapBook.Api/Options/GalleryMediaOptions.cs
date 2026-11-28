using System.Security.Cryptography;

namespace ScrapBook.Api.Options;

public sealed class GalleryMediaOptions
{
    private const string Section = "GalleryMedia";

    private GalleryMediaOptions(string origin, string bucket, string keyPairId, RSA privateKey)
    {
        Origin = origin;
        Bucket = bucket;
        KeyPairId = keyPairId;
        PrivateKey = privateKey;
    }

    public string Origin { get; }
    public string Bucket { get; }
    public string KeyPairId { get; }
    public RSA PrivateKey { get; }

    public static GalleryMediaOptions? FromConfiguration(IConfiguration configuration, bool development)
    {
        var section = configuration.GetSection(Section);
        var origin = section["Origin"];
        var bucket = section["Bucket"];
        var keyPairId = section["KeyPairId"];
        var pem = section["PrivateKeyPem"];
        if (string.IsNullOrEmpty(origin) && string.IsNullOrEmpty(bucket)
            && string.IsNullOrEmpty(keyPairId) && string.IsNullOrEmpty(pem))
        {
            return null;
        }

        if (origin is null || !IsAllowedOrigin(origin, development))
        {
            throw new StartupConfigurationException(Section + ":Origin");
        }

        if (bucket is not { Length: >= 3 and <= 63 } || !IsBucketLetterOrDigit(bucket[0]) || !IsBucketLetterOrDigit(bucket[^1])
            || !bucket.All(character => IsBucketLetterOrDigit(character) || character is '.' or '-'))
        {
            throw new StartupConfigurationException(Section + ":Bucket");
        }

        if (keyPairId is not { Length: > 0 }
            || !keyPairId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new StartupConfigurationException(Section + ":KeyPairId");
        }

        return new GalleryMediaOptions(origin, bucket, keyPairId, ReadPrivateKey(pem));
    }

    private static bool IsAllowedOrigin(string value, bool development)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || value != uri.GetLeftPart(UriPartial.Authority) || (uri.IdnHost != uri.Host && uri.Host != "[::1]"))
        {
            return false;
        }

        if (uri.Host is "localhost" or "127.0.0.1" or "[::1]")
        {
            return development && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        return uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType == UriHostNameType.Dns && uri.IsDefaultPort
            && !uri.IsLoopback;
    }

    private static RSA ReadPrivateKey(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            throw new StartupConfigurationException(Section + ":PrivateKeyPem");
        }

        var key = RSA.Create();
        try
        {
            key.ImportFromPem(pem);
            if (key.KeySize == 2048)
            {
                _ = key.SignData(Array.Empty<byte>(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                return key;
            }
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new StartupConfigurationException(Section + ":PrivateKeyPem");
        }

        key.Dispose();
        throw new StartupConfigurationException(Section + ":PrivateKeyPem");
    }

    private static bool IsBucketLetterOrDigit(char value) => value is >= 'a' and <= 'z' or >= '0' and <= '9';
}
