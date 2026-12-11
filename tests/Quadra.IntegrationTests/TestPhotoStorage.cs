using NSubstitute;
using Quadra.Infrastructure.Storage;

namespace Quadra.IntegrationTests;

internal static class TestPhotoStorage
{
    /// <summary>A substitute photo storage whose uploads fit the size limit unless a test says otherwise.</summary>
    public static IProfilePhotoStorage Create()
    {
        var storage = Substitute.For<IProfilePhotoStorage>();
        // Accepts the caller's own keys unchanged (no copy to users/{id}/{kind}/ in these tests).
        storage.PublishPhotoAsync(default!, default, default, default)
            .ReturnsForAnyArgs(c => PhotoKeys.IsOwnedBy(c.ArgAt<string>(0), c.ArgAt<Guid>(1)) ? c.ArgAt<string>(0) : null);
        storage.ListAsync(default!, default).ReturnsForAnyArgs(Array.Empty<string>());
        return storage;
    }
}
