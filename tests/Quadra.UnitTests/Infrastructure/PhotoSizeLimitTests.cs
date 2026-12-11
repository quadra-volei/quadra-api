using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quadra.Infrastructure.Storage;

namespace Quadra.UnitTests.Infrastructure;

/// <summary>
/// SEC-13: a presigned PUT cannot cap the upload size, so the API checks the uploaded object
/// before saving its key, and deletes an oversized one.
/// </summary>
public sealed class PhotoSizeLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly string Key = $"users/{Owner:D}/avatar/a.jpg";

    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();

    private S3ProfilePhotoStorage CreateSut() => new(
        _s3,
        Options.Create(new ProfilePhotoStorageOptions { ProfilePhotosBucket = "photos", MaxPhotoBytes = 1000 }),
        TimeProvider.System);

    private void GivenObjectOf(string key, long bytes) =>
        _s3.GetObjectMetadataAsync("photos", key, Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { ContentLength = bytes });

    private void GivenNoObject(string key) =>
        _s3.GetObjectMetadataAsync("photos", key, Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("not found") { StatusCode = HttpStatusCode.NotFound });

    [Fact]
    public async Task A_published_photo_within_the_limit_is_kept()
    {
        GivenObjectOf(Key, 1000);

        (await CreateSut().PublishPhotoAsync(Key, Owner, PhotoKind.Avatar, Ct)).Should().Be(Key);
        await _s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task An_oversized_photo_is_refused_and_deleted()
    {
        GivenObjectOf(Key, 1001);

        (await CreateSut().PublishPhotoAsync(Key, Owner, PhotoKind.Avatar, Ct)).Should().BeNull();
        await _s3.Received(1).DeleteObjectAsync("photos", Key, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_key_with_no_uploaded_object_is_refused()
    {
        GivenNoObject(Key);

        (await CreateSut().PublishPhotoAsync(Key, Owner, PhotoKind.Avatar, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("uploads/{other}/a.jpg")]
    [InlineData("users/{other}/avatar/a.jpg")]
    [InlineData("profiles/{other}/photo/a.jpg")]
    [InlineData("users/{owner}/../{other}/avatar/a.jpg")]
    [InlineData("users/{owner}/")]
    [InlineData("a.jpg")]
    public async Task A_key_outside_the_callers_folders_is_refused_without_touching_the_bucket(string template)
    {
        var key = template.Replace("{owner}", Owner.ToString("D")).Replace("{other}", Guid.NewGuid().ToString("D"));

        (await CreateSut().PublishPhotoAsync(key, Owner, PhotoKind.Post, Ct)).Should().BeNull();
        _s3.ReceivedCalls().Should().BeEmpty();
    }

    // Audit 2026-11-24, photo-check-bypass-by-presigned-put-reuse: the upload URL writes to an
    // upload key; a checked upload is copied to the key reads use (by kind, #119), and the upload deleted.
    private static readonly string Upload = $"uploads/{Owner:D}/a.jpg";

    [Theory]
    [InlineData(PhotoKind.Avatar, "avatar")]
    [InlineData(PhotoKind.Card, "card")]
    [InlineData(PhotoKind.Post, "posts")]
    [InlineData(PhotoKind.MatchCover, "match-covers")]
    [InlineData(PhotoKind.Ad, "ads")]
    public async Task A_checked_upload_is_published_in_the_folder_of_its_kind(PhotoKind kind, string folder)
    {
        var published = $"users/{Owner:D}/{folder}/a.jpg";
        GivenObjectOf(Upload, 10);

        (await CreateSut().PublishPhotoAsync(Upload, Owner, kind, Ct)).Should().Be(published);

        await _s3.Received(1).CopyObjectAsync("photos", Upload, "photos", published, Arg.Any<CancellationToken>());
        await _s3.Received(1).DeleteObjectAsync("photos", Upload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Saving_the_same_upload_again_answers_the_published_photo()
    {
        var published = $"users/{Owner:D}/posts/a.jpg";
        GivenNoObject(Upload);
        GivenObjectOf(published, 10);

        (await CreateSut().PublishPhotoAsync(Upload, Owner, PhotoKind.Post, Ct)).Should().Be(published);
        await _s3.DidNotReceiveWithAnyArgs().CopyObjectAsync(default!, default!, default!, default!, Ct);
    }

    [Fact]
    public async Task A_legacy_upload_key_is_published_in_the_new_layout()
    {
        var legacy = $"profiles/{Owner:D}/upload/a.jpg";
        GivenObjectOf(legacy, 10);

        (await CreateSut().PublishPhotoAsync(legacy, Owner, PhotoKind.MatchCover, Ct))
            .Should().Be($"users/{Owner:D}/match-covers/a.jpg");
    }

    [Fact]
    public async Task A_legacy_photo_key_sent_back_unchanged_is_kept()
    {
        var legacy = $"profiles/{Owner:D}/photo/a.jpg";
        GivenObjectOf(legacy, 10);

        (await CreateSut().PublishPhotoAsync(legacy, Owner, PhotoKind.Avatar, Ct)).Should().Be(legacy);
        await _s3.DidNotReceiveWithAnyArgs().CopyObjectAsync(default!, default!, default!, default!, Ct);
    }

    [Theory]
    [InlineData("users/{owner}/avatar/a.jpg", "users/{owner}/avatar/a.jpg")]
    [InlineData("profiles/{owner}/photo/a.jpg", "profiles/{owner}/photo/a.jpg")]
    [InlineData("profiles/{owner}/upload/a.jpg", "profiles/{owner}/photo/a.jpg")]
    public async Task Reads_are_served_from_the_stored_key_and_legacy_uploads_from_their_photo_copy(string stored, string read)
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns(c => "signed:" + c.Arg<GetPreSignedUrlRequest>().Key);
        string Fill(string t) => t.Replace("{owner}", Owner.ToString("D"));

        (await CreateSut().GetReadUrlAsync(Fill(stored), Ct)).Should().Be("signed:" + Fill(read));
    }

    [Fact]
    public void A_new_upload_key_holds_only_the_account_id_and_a_random_name()
    {
        PhotoKeys.NewUpload(Owner, "jpg").Should().MatchRegex($"^uploads/{Owner:D}/[0-9a-f]{{8}}(-[0-9a-f]{{4}}){{3}}-[0-9a-f]{{12}}\\.jpg$");
    }
}
