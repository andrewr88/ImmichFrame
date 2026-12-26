using ImmichFrame.Core.Immich.Client.Models;
using AlbumResponseDto = ImmichFrame.Core.Models.AlbumResponseDto;
using AssetFaceResponseDto = ImmichFrame.Core.Models.AssetFaceResponseDto;
using AssetResponseDto = ImmichFrame.Core.Models.AssetResponseDto;
using PersonResponseDto = ImmichFrame.Core.Models.PersonResponseDto;
using TagResponseDto = ImmichFrame.Core.Models.TagResponseDto;

namespace ImmichFrame.Core.Immich;

/// <summary>
/// The Immich endpoints ImmichFrame uses. Responses are mapped to ImmichFrame's own models, so the
/// generated client (<c>ImmichFrame.Core.Immich.Client</c>) stays an implementation detail of
/// <see cref="ImmichApi"/>. Request bodies use the generated search DTOs, which mirror Immich's search
/// filter one to one.
/// </summary>
/// <remarks>
/// Every method throws <see cref="ImmichApiException"/> when Immich answers with anything but success,
/// or with something that cannot be read as the answer to what it was asked. Not reaching Immich at
/// all, and losing it partway through an answer, stay the <see cref="HttpClient"/>'s own exceptions.
/// </remarks>
public interface IImmichApi
{
    /// <summary>The Immich API base URL, e.g. <c>https://photos.example/api</c>.</summary>
    string BaseUrl { get; }

    Task<ImmichServerVersion> GetServerVersionAsync(CancellationToken ct = default);

    Task<AssetResponseDto> GetAssetInfoAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<AssetFaceResponseDto>> GetFacesAsync(Guid assetId, CancellationToken ct = default);

    /// <summary>The albums that contain the asset.</summary>
    Task<IReadOnlyList<AlbumResponseDto>> GetAlbumsForAssetAsync(Guid assetId, CancellationToken ct = default);

    Task<IReadOnlyList<AlbumResponseDto>> GetAllAlbumsAsync(CancellationToken ct = default);

    /// <summary>One page of the account's people, counted from 1, without the ones hidden in Immich.</summary>
    Task<ImmichPeoplePage> GetPeopleAsync(long page, int size, CancellationToken ct = default);

    Task<ImmichFileResponse> GetPersonThumbnailAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<TagResponseDto>> GetAllTagsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<AssetResponseDto>> SearchRandomAsync(RandomSearchDto request, CancellationToken ct = default);

    /// <summary>The number of assets matching the search.</summary>
    Task<long> CountAssetsAsync(StatisticsSearchDto request, CancellationToken ct = default);

    /// <summary>One page of the assets matching the search, by id.</summary>
    Task<ImmichAssetIdsPage> SearchAssetIdsAsync(MetadataSearchDto request, CancellationToken ct = default);

    Task<IReadOnlyList<ImmichMemory>> SearchMemoriesAsync(DateOnly day, MemoryType type, CancellationToken ct = default);

    /// <summary>The preview-size image of an asset, with Immich's edits (crop, rotation) applied.</summary>
    Task<ImmichFileResponse> GetAssetPreviewAsync(Guid id, CancellationToken ct = default);

    /// <summary>The video stream of an asset. Pass the client's Range header through for partial content.</summary>
    Task<ImmichFileResponse> PlayAssetVideoAsync(Guid id, string? rangeHeader = null, CancellationToken ct = default);
}

public record ImmichServerVersion(long Major, long Minor, long Patch, long? Prerelease)
{
    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

/// <param name="Total">The number of people on every page together.</param>
public record ImmichPeoplePage(IReadOnlyList<PersonResponseDto> People, long Total, bool HasNextPage);

/// <param name="NextCursor">What to ask for the next page with, or null when this is the last one.</param>
public record ImmichAssetIdsPage(IReadOnlyList<Guid> AssetIds, string? NextCursor);

/// <param name="Year">
/// The year an on-this-day memory's photos were taken in, but the year the person was born for a birthday.
/// </param>
public record ImmichMemory(MemoryType? Type, int? Year, IReadOnlyList<AssetResponseDto> Assets);

/// <summary>
/// A binary response from Immich. Owns the underlying HTTP response: dispose it once the stream has been read.
/// </summary>
public sealed class ImmichFileResponse(
    int statusCode,
    Stream stream,
    string? contentType,
    string? contentRange,
    long? contentLength,
    IDisposable? owner = null) : IDisposable
{
    public int StatusCode { get; } = statusCode;

    /// <summary>The body, as Immich sends it: the response is handed over before it has all arrived.</summary>
    public Stream Stream { get; } = stream;

    /// <summary>The Content-Type header as Immich wrote it, parameters and all.</summary>
    public string? ContentType { get; } = contentType;

    public string? ContentRange { get; } = contentRange;
    public long? ContentLength { get; } = contentLength;

    public void Dispose()
    {
        Stream.Dispose();
        owner?.Dispose();
    }
}
