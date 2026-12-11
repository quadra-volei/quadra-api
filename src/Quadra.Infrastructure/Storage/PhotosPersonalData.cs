using Quadra.Shared.Contracts;

namespace Quadra.Infrastructure.Storage;

/// <summary>
/// Photo part of account export and deletion (SEC-14): every upload of a person (profile photo,
/// posts, match covers, card background, ads) lives in their folders (<see cref="PhotoKeys.FoldersOf"/>:
/// <c>uploads/{userId}/</c>, <c>users/{userId}/</c> and the legacy <c>profiles/{userId}/</c>).
/// Export lists the keys; deletion removes the folders. The modules clear their own keys that
/// point there (match covers and paid ads that outlive the account), so nothing links to a gone file.
/// </summary>
public sealed class PhotosPersonalData : IPersonalDataStore
{
    private readonly IProfilePhotoStorage _storage;

    public PhotosPersonalData(IProfilePhotoStorage storage)
    {
        _storage = storage;
    }

    public string Section => "photos";

    public async Task<object> ExportAsync(Guid userId, CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        foreach (var folder in PhotoKeys.FoldersOf(userId))
        {
            keys.AddRange(await _storage.ListAsync(folder, cancellationToken));
        }

        return new { Keys = keys };
    }

    public async Task EraseAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var folder in PhotoKeys.FoldersOf(userId))
        {
            await _storage.DeleteAllAsync(folder, cancellationToken);
        }
    }
}
