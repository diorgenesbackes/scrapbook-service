using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using ScrapBook.Domain.Models;
using ScrapBook.Infrastructure.Storage;

namespace ScrapBook.UnitTests.Storage;

public sealed class CloudFrontPlaybackSignerTests
{
    private const string Origin = "https://media.example.test";
    private const string Bucket = "scrapbook-media";
    private const string Prefix = "submissions/transcode-output/101/47a30fd4c9314fbb84b6440cd832b9f2/";
    private static readonly DateTimeOffset Deadline = DateTimeOffset.Parse("2033-02-28T03:02:00Z");

    [Theory]
    [InlineData("playback.m4a")]
    [InlineData("playback.mp4")]
    public async Task SignsTheExactCanonicalPlaybackPathAndObjectVersionAsync(string filename)
    {
        const string version = "Audio+v/2 =";
        const string escapedVersion = "Audio%2Bv%2F2%20%3D";
        using var privateKey = RSA.Create(2048);
        using var publicKey = RSA.Create();
        publicKey.ImportParameters(privateKey.ExportParameters(false));
        using var signer = new CloudFrontGalleryMediaSigner(Origin, Bucket, "KEYPAIR", privateKey);
        var key = Prefix + filename;

        var result = await signer.SignAsync(new GalleryMediaObjectModel(Bucket, key, version), Deadline, CancellationToken.None);

        var url = new Uri(Assert.IsType<string>(result));
        var query = QueryHelpers.ParseQuery(url.Query);
        var epoch = Deadline.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(Origin, url.GetLeftPart(UriPartial.Authority));
        Assert.Equal("/" + key, url.AbsolutePath);
        Assert.Equal(version, query["versionId"].ToString());
        Assert.Equal(epoch, query["Expires"].ToString());
        Assert.Equal("KEYPAIR", query["Key-Pair-Id"].ToString());
        Assert.Equal("SHA256", query["Hash-Algorithm"].ToString());

        var signature = Convert.FromBase64String(query["Signature"].ToString().Replace('-', '+').Replace('_', '=').Replace('~', '/'));
        var resource = Origin + "/" + key + "?versionId=";
        Assert.True(publicKey.VerifyData(Policy(resource + escapedVersion, epoch), signature,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(publicKey.VerifyData(Policy(resource + "old-version", epoch), signature,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Theory]
    [InlineData("other-bucket", Prefix + "playback.m4a", "v2")]
    [InlineData(Bucket, "submissions/original/101/input.mp4", "v2")]
    [InlineData(Bucket, "submissions/derived/101/47a30fd4c9314fbb84b6440cd832b9f2/playback.m4a", "v2")]
    [InlineData(Bucket, "submissions/transcode-output/0101/47a30fd4c9314fbb84b6440cd832b9f2/playback.mp4", "v2")]
    [InlineData(Bucket, "submissions/transcode-output/101/47A30FD4C9314FBB84B6440CD832B9F2/playback.mp4", "v2")]
    [InlineData(Bucket, Prefix + "original.mp4", "v2")]
    [InlineData(Bucket, Prefix + "playback.mp3", "v2")]
    [InlineData(Bucket, Prefix + "playback.m4a", "null")]
    [InlineData(Bucket, Prefix + "playback.mp4", "")]
    public async Task RefusesUntrustedOrUnversionedPlaybackReferencesAsync(string bucket, string key, string version)
    {
        using var signer = new CloudFrontGalleryMediaSigner(Origin, Bucket, "KEYPAIR", RSA.Create(2048));

        var result = await signer.SignAsync(new GalleryMediaObjectModel(bucket, key, version), Deadline, CancellationToken.None);

        Assert.Null(result);
    }

    private static byte[] Policy(string resource, string epoch) => Encoding.UTF8.GetBytes(
        "{\"Statement\":[{\"Resource\":\"" + resource + "\",\"Condition\":{\"DateLessThan\":{\"AWS:EpochTime\":" + epoch + "}}}]}");
}
