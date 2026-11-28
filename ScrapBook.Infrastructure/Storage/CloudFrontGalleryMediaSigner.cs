using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Interfaces;
using ScrapBook.Domain.Models;

namespace ScrapBook.Infrastructure.Storage;

public sealed class CloudFrontGalleryMediaSigner(string origin, string bucket, string keyPairId, RSA privateKey)
    : IGalleryMediaSigner, IDisposable
{
    private static readonly Regex VariantKey = new(
        @"\Asubmissions/(?:derived/[1-9][0-9]*/[0-9a-f]{32}/(?:image|thumbnail)\.jpg|transcode-output/[1-9][0-9]{0,18}/[0-9a-f]{32}/playback\.(?:m4a|mp4))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly SemaphoreSlim signing = new(1, 1);

    public async Task<string?> SignAsync(GalleryMediaObjectModel media, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (media.Bucket != bucket || !VariantKey.IsMatch(media.ObjectKey) || string.IsNullOrWhiteSpace(media.VersionId)
            || media.VersionId == "null" || Encoding.UTF8.GetByteCount(media.VersionId) > 1024)
        {
            return null;
        }

        var resource = origin + "/" + media.ObjectKey + "?versionId=" + Uri.EscapeDataString(media.VersionId);
        var epoch = expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var policy = "{\"Statement\":[{\"Resource\":\"" + resource
            + "\",\"Condition\":{\"DateLessThan\":{\"AWS:EpochTime\":" + epoch + "}}}]}";
        var signature = await SignPolicyAsync(policy, cancellationToken);
        return $"{resource}&Expires={epoch}&Signature={signature}&Key-Pair-Id={keyPairId}&Hash-Algorithm=SHA256";
    }

    private async Task<string> SignPolicyAsync(string policy, CancellationToken cancellationToken)
    {
        await signing.WaitAsync(cancellationToken);
        try
        {
            var signature = privateKey.SignData(Encoding.UTF8.GetBytes(policy), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            cancellationToken.ThrowIfCancellationRequested();
            return Convert.ToBase64String(signature).Replace('+', '-').Replace('=', '_').Replace('/', '~');
        }
        catch (CryptographicException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GalleryMediaSigningUnavailableException(error);
        }
        finally
        {
            signing.Release();
        }
    }

    public void Dispose()
    {
        privateKey.Dispose();
        signing.Dispose();
    }
}
