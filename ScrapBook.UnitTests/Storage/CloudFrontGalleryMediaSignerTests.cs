using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using ScrapBook.Domain.Exceptions;
using ScrapBook.Domain.Models;
using ScrapBook.Infrastructure.Storage;

namespace ScrapBook.UnitTests.Storage;

public sealed class CloudFrontGalleryMediaSignerTests
{
    private const string Origin = "https://media.example.test";
    private const string Bucket = "scrapbook-photos";
    private const string KeyPairId = "TESTKEY123";
    private const string KeyPrefix = "submissions/derived/101/47a30fd4c9314fbb84b6440cd832b9f2/";
    private static readonly DateTimeOffset ExpiresAt = DateTimeOffset.Parse("2033-02-28T03:02:00Z");

    [Theory]
    [InlineData("image.jpg")]
    [InlineData("thumbnail.jpg")]
    public async Task SignAsync_UsesExactVersionAndDeadlineInTheSha256Signature(string fileName)
    {
        const string version = "A+v/=2 &";
        const string escapedVersion = "A%2Bv%2F%3D2%20%26";
        using var privateKey = RSA.Create(2048);
        using var publicKey = RSA.Create();
        publicKey.ImportParameters(privateKey.ExportParameters(false));
        using var signer = new CloudFrontGalleryMediaSigner(Origin, Bucket, KeyPairId, privateKey);
        var key = KeyPrefix + fileName;

        var url = await signer.SignAsync(new GalleryMediaObjectModel(Bucket, key, version), ExpiresAt,
            CancellationToken.None);

        var signedUrl = new Uri(Assert.IsType<string>(url));
        var query = QueryHelpers.ParseQuery(signedUrl.Query);
        var epoch = ExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(Origin, signedUrl.GetLeftPart(UriPartial.Authority));
        Assert.Equal("/" + key, signedUrl.AbsolutePath);
        Assert.Equal(version, query["versionId"].ToString());
        Assert.Equal(epoch, query["Expires"].ToString());
        Assert.Equal(KeyPairId, query["Key-Pair-Id"].ToString());
        Assert.Equal("SHA256", query["Hash-Algorithm"].ToString());

        var signature = Convert.FromBase64String(query["Signature"].ToString().Replace('-', '+').Replace('_', '=').Replace('~', '/'));
        var resource = Origin + "/" + key + "?versionId=" + escapedVersion;
        var policy = CannedPolicy(resource, epoch);
        Assert.True(publicKey.VerifyData(policy, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(publicKey.VerifyData(CannedPolicy(resource.Replace(escapedVersion, "different-version"), epoch),
            signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Theory]
    [InlineData("other-bucket", KeyPrefix + "image.jpg", "v1")]
    [InlineData(Bucket, "submissions/original/101/photo.jpg", "v1")]
    [InlineData(Bucket, "submissions/derived/0101/47a30fd4c9314fbb84b6440cd832b9f2/image.jpg", "v1")]
    [InlineData(Bucket, KeyPrefix + "image.png", "v1")]
    [InlineData(Bucket, KeyPrefix + "thumbnail.jpg ", "v1")]
    [InlineData(Bucket, KeyPrefix + "image.jpg", "")]
    [InlineData(Bucket, KeyPrefix + "image.jpg", " ")]
    [InlineData(Bucket, KeyPrefix + "image.jpg", "null")]
    public async Task SignAsync_RejectsObjectsOutsideTheVersionedPhotoContract(string bucket, string key, string version)
    {
        using var signer = new CloudFrontGalleryMediaSigner(Origin, Bucket, KeyPairId, RSA.Create(2048));

        var result = await signer.SignAsync(new GalleryMediaObjectModel(bucket, key, version), ExpiresAt,
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task SignAsync_PropagatesCancellationBeforeIssuingAUrl()
    {
        using var signer = new CloudFrontGalleryMediaSigner(Origin, Bucket, KeyPairId, RSA.Create(2048));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signer.SignAsync(
            new GalleryMediaObjectModel(Bucket, KeyPrefix + "image.jpg", "v1"), ExpiresAt, cancellation.Token));
    }

    private static byte[] CannedPolicy(string resource, string epoch) => Encoding.UTF8.GetBytes(
        "{\"Statement\":[{\"Resource\":\"" + resource + "\",\"Condition\":{\"DateLessThan\":{\"AWS:EpochTime\":" + epoch + "}}}]}");
}
