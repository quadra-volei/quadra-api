namespace Quadra.Infrastructure.Storage;

/// <summary>A presigned upload target for a profile photo.</summary>
public sealed record PhotoUploadTarget(string UploadUrl, DateTimeOffset ExpiresAt);

/// <summary>
/// Abstraction over profile-photo object storage (any S3-compatible service). The API is never in
/// the binary path: clients upload directly to the bucket via a presigned PUT URL and read via a
/// short-lived GET URL. Photos are optional — when no bucket is configured,
/// <see cref="UnconfiguredProfilePhotoStorage"/> is used and profiles simply have no photo.
/// </summary>
public interface IProfilePhotoStorage
{
    /// <summary>
    /// Creates a short-lived presigned PUT URL the client uses to upload the photo bytes for
    /// <paramref name="objectKey"/> with the given <paramref name="contentType"/>. Throws
    /// <see cref="ProfilePhotoStorageUnavailableException"/> when no storage is configured.
    /// </summary>
    Task<PhotoUploadTarget> CreateUploadUrlAsync(
        string objectKey,
        string contentType,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates a short-lived presigned GET URL to read the object at <paramref name="objectKey"/>,
    /// or returns <c>null</c> when no storage is configured.
    /// </summary>
    Task<string?> GetReadUrlAsync(string objectKey, CancellationToken cancellationToken);

    /// <summary>
    /// Checks the photo the caller saves as a <paramref name="kind"/> and answers the key to store, or
    /// <c>null</c> when it is refused. A fresh upload (<c>uploads/{userId}/{file}</c>) must exist, be at
    /// most <see cref="ProfilePhotoStorageOptions.MaxPhotoBytes"/> (SEC-13) and pass the content check
    /// (DECISIONS #76); it is then copied to <c>users/{userId}/{kind}/{file}</c> and the upload deleted,
    /// so the still-valid upload URL can never replace it. A key already published (the app sends the
    /// saved key back unchanged) is checked again and kept. A key outside the caller's folders, a
    /// missing object or a refused one answers <c>null</c>; a refused object is deleted. With no
    /// storage configured the key is answered unchanged (no object can exist, no URL is ever served).
    /// </summary>
    Task<string?> PublishPhotoAsync(string objectKey, Guid ownerId, PhotoKind kind, CancellationToken cancellationToken);

    /// <summary>
    /// Every object key under <paramref name="prefix"/>, one of a person's folders
    /// (<see cref="PhotoKeys.FoldersOf"/>). Empty when no storage is configured.
    /// </summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every object under <paramref name="prefix"/> and answers how many went. Used by account
    /// deletion (SEC-14). Does nothing when no storage is configured.
    /// </summary>
    Task<int> DeleteAllAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the person's uploads that were never saved (still under <c>uploads/{userId}/</c>)
    /// and are older than <paramref name="olderThan"/>. Nothing to do when no storage is configured.
    /// </summary>
    Task<int> DeleteStaleUploadsAsync(Guid userId, TimeSpan olderThan, CancellationToken cancellationToken) =>
        Task.FromResult(0);
}

/// <summary>What a saved photo is for; names its folder under <c>users/{userId}/</c>.</summary>
public enum PhotoKind
{
    Avatar,
    Card,
    Post,
    MatchCover,
    Ad,
}

/// <summary>
/// Layout of the photo bucket (DECISIONS #119). One bucket per environment (<c>photos</c>,
/// <c>photos-dev</c>); inside it:
/// <code>
/// uploads/{userId}/{uuid}.{ext}               presigned PUT target, never served; gone once saved or after 1 h
/// users/{userId}/avatar/{uuid}.{ext}          profile photo
/// users/{userId}/card/{uuid}.{ext}            card background
/// users/{userId}/posts/{uuid}.{ext}           post photo
/// users/{userId}/match-covers/{uuid}.{ext}    cover of a match the person organizes
/// users/{userId}/ads/{uuid}.{ext}             photo of an ad the person bought
/// </code>
/// The database stores the published <c>users/…</c> key. Everything of a person sits under
/// <c>uploads/{userId}/</c> and <c>users/{userId}/</c>, so account deletion removes two folders.
/// Keys never carry names, phones or other personal data: only the account id and a random file
/// name. Legacy keys (<c>profiles/{userId}/photo/…</c> and <c>profiles/{userId}/upload/…</c>, before
/// #119) are still read, accepted when the app sends them back and erased with the account until
/// the objects are moved; then <see cref="LegacyRoot"/> goes.
/// </summary>
public static class PhotoKeys
{
    public const string UploadsRoot = "uploads/";
    public const string UsersRoot = "users/";
    public const string LegacyRoot = "profiles/";

    private const string LegacyUploadSegment = "/upload/";
    private const string LegacyPhotoSegment = "/photo/";

    /// <summary>A fresh upload key for <paramref name="userId"/>.</summary>
    public static string NewUpload(Guid userId, string extension) =>
        $"{UploadsRoot}{userId:D}/{Guid.NewGuid():D}.{extension}";

    /// <summary>Folder of <paramref name="userId"/>'s unsaved uploads.</summary>
    public static string UploadsOf(Guid userId) => $"{UploadsRoot}{userId:D}/";

    /// <summary>Every folder holding <paramref name="userId"/>'s objects (export and erasure).</summary>
    public static IReadOnlyList<string> FoldersOf(Guid userId) =>
        [UploadsOf(userId), $"{UsersRoot}{userId:D}/", $"{LegacyRoot}{userId:D}/"];

    /// <summary>The folder name of a <see cref="PhotoKind"/> under <c>users/{userId}/</c>.</summary>
    public static string FolderName(PhotoKind kind) => kind switch
    {
        PhotoKind.Avatar => "avatar",
        PhotoKind.Card => "card",
        PhotoKind.Post => "posts",
        PhotoKind.MatchCover => "match-covers",
        PhotoKind.Ad => "ads",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>True when <paramref name="objectKey"/> is in one of <paramref name="userId"/>'s folders.</summary>
    public static bool IsOwnedBy(string objectKey, Guid userId) =>
        !objectKey.Contains("..", StringComparison.Ordinal)
        && FoldersOf(userId).Any(f => objectKey.StartsWith(f, StringComparison.Ordinal) && objectKey.Length > f.Length);

    /// <summary>True for a key the presigned PUT writes to (never served as it is).</summary>
    public static bool IsUpload(string objectKey) =>
        objectKey.StartsWith(UploadsRoot, StringComparison.Ordinal)
        || (objectKey.StartsWith(LegacyRoot, StringComparison.Ordinal) && objectKey.Contains(LegacyUploadSegment, StringComparison.Ordinal));

    /// <summary>The key an upload of <paramref name="ownerId"/> is published to as a <paramref name="kind"/>.</summary>
    public static string PublishedAs(string uploadKey, Guid ownerId, PhotoKind kind) =>
        $"{UsersRoot}{ownerId:D}/{FolderName(kind)}/{uploadKey[(uploadKey.LastIndexOf('/') + 1)..]}";

    /// <summary>
    /// The key a stored key is read from. Only a legacy upload key (saved before #119, when the
    /// database kept the upload key) differs: it is served from its <c>/photo/</c> copy.
    /// </summary>
    public static string ReadKey(string objectKey) =>
        objectKey.StartsWith(LegacyRoot, StringComparison.Ordinal) && objectKey.Contains(LegacyUploadSegment, StringComparison.Ordinal)
            ? objectKey.Replace(LegacyUploadSegment, LegacyPhotoSegment, StringComparison.Ordinal)
            : objectKey;
}

/// <summary>
/// Photo uploads were requested but no object storage is configured. Maps to HTTP 503.
/// </summary>
public sealed class ProfilePhotoStorageUnavailableException : Exception
{
    public ProfilePhotoStorageUnavailableException()
        : base("Profile photo storage is not configured.")
    {
    }
}
