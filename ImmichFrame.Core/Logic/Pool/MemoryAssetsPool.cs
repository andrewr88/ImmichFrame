using ImmichFrame.Core.Helpers;
using ImmichFrame.Core.Immich;
using ImmichFrame.Core.Immich.Client.Models;
using ImmichFrame.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using AssetResponseDto = ImmichFrame.Core.Models.AssetResponseDto;
using AssetTypeEnum = ImmichFrame.Core.Models.AssetTypeEnum;
using ExifResponseDto = ImmichFrame.Core.Models.ExifResponseDto;

namespace ImmichFrame.Core.Logic.Pool;

public class MemoryAssetsPool(IImmichApi immichApi, IAccountSettings accountSettings) : CachingApiAssetsPool(new DailyApiCache())
{
    private const string ExcludedAlbumsCacheKey = "ExcludedAlbums";

    // The most a search hands back at once.
    private const int SearchPageSize = 1000;

    protected override async Task<IEnumerable<AssetResponseDto>> LoadAssets(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);

        // One request for each kind of memory the account shows. One that fails fails the whole load,
        // because what loads is kept until midnight: a kind passed over would be missing all day.
        var memories = new List<ImmichMemory>();
        foreach (var type in ShownMemoryTypes())
        {
            memories.AddRange(await immichApi.SearchMemoriesAsync(today, type, ct));
        }

        var memoryAssets = new List<AssetResponseDto>();
        foreach (var memory in memories)
        {
            var assets = memory.Assets.ToList();

            // The year of a birthday is the year the person was born, rather than the year its photos
            // were taken, so each of those is dated by its own.
            var yearTaken = memory.Type == MemoryType.Birthday ? null : memory.Year;

            if (!accountSettings.ShowVideos)
            {
                assets = assets.Where(a => a.Type == AssetTypeEnum.Image).ToList();
            }

            foreach (var asset in assets)
            {
                if (asset.ExifInfo == null)
                {
                    var assetInfo = await immichApi.GetAssetInfoAsync(asset.Id, ct);
                    asset.ExifInfo = assetInfo.ExifInfo;
                    asset.People = assetInfo.People;
                }

                // ExifInfo is optional in the Immich API, so the full asset info can lack it too
                asset.ExifInfo ??= new ExifResponseDto();
                var yearsAgo = today.Year - (yearTaken ?? asset.LocalDateTime.Year);
                asset.ExifInfo.Description = $"{yearsAgo} {(yearsAgo == 1 ? "year" : "years")} ago";
            }

            memoryAssets.AddRange(assets);
        }

        return await ShownByAccount(memoryAssets);
    }

    private IEnumerable<MemoryType> ShownMemoryTypes()
    {
        if (accountSettings.ShowOnThisDayMemories)
        {
            yield return MemoryType.On_this_day;
        }

        if (accountSettings.ShowBirthdayMemories)
        {
            yield return MemoryType.Birthday;
        }
    }

    /// <summary>
    /// The memories the account's settings let through. The rest of the account's photos are filtered
    /// by Immich's search, but memories come from elsewhere, so they are filtered here instead - to the
    /// same settings, read the same way: both ends of the date range inclusive, and a rating met by
    /// any photo rated at least that. Anything but an image or a video is never shown.
    /// </summary>
    private async Task<List<AssetResponseDto>> ShownByAccount(List<AssetResponseDto> assets)
    {
        var takenAfter = accountSettings.ImagesFromDate
            ?? (accountSettings.ImagesFromDays is int days ? DateTime.Today.AddDays(-days) : null);
        var takenBefore = accountSettings.ImagesUntilDate;
        var rating = accountSettings.Rating;

        var shown = assets.Where(asset =>
                (asset.Type == AssetTypeEnum.Image || (asset.Type == AssetTypeEnum.Video && accountSettings.ShowVideos))
                && (accountSettings.ShowArchived || !asset.IsArchived)
                && (takenAfter == null || asset.ExifInfo?.DateTimeOriginal >= takenAfter)
                && (takenBefore == null || asset.ExifInfo?.DateTimeOriginal <= takenBefore)
                && (rating == null || asset.ExifInfo?.Rating >= rating))
            .ToList();

        // On a day with no memories to show, the excluded albums are not searched at all.
        if (shown.Count == 0 || accountSettings.ExcludedAlbums is not { Count: > 0 } excludedAlbums)
        {
            return shown;
        }

        // Without a request's token: this is part of the memories' own load, which is cached and shared
        // with every request. Kept as long as the memories are, until the day is out.
        var excludedIds = await Cache.GetOrAddAsync(ExcludedAlbumsCacheKey, () => LoadAssetIds(excludedAlbums));
        return shown.Where(asset => !excludedIds.Contains(asset.Id)).ToList();
    }

    /// <summary>
    /// The ids of every asset in <paramref name="albums"/>, in one search paged through by its cursor.
    /// Looked for in each visibility the account shows a memory in, so that what is excluded does not
    /// rest on which of them Immich would search when it is not told.
    /// </summary>
    private async Task<HashSet<Guid>> LoadAssetIds(List<Guid> albums)
    {
        var ids = new HashSet<Guid>();
        string? cursor = null;
        while (true)
        {
            var page = await immichApi.SearchAssetIdsAsync(new MetadataSearchDto
            {
                Size = SearchPageSize,
                Cursor = cursor,
                Filter = new SearchFilter
                {
                    AlbumIds = new IdsFilter { Any = SearchFilters.Ids(albums) },
                    Visibility = SearchFilters.Visibility(accountSettings)
                }
            }, CancellationToken.None);

            ids.UnionWith(page.AssetIds);

            // A server that hands back the cursor it was just sent would be asked for the same page
            // forever, and every frame request waits on this load. Paging stops there instead, with the
            // ids found so far.
            if (string.IsNullOrEmpty(page.NextCursor) || page.NextCursor == cursor)
            {
                return ids;
            }

            cursor = page.NextCursor;
        }
    }
}

class DailyApiCache : ApiCache
{
    public DailyApiCache() : base(() => new MemoryCacheEntryOptions
    {
        AbsoluteExpiration = ExpiryFor(DateTimeOffset.Now)
    }
    )
    {
    }

    /// <summary>
    /// The midnight that ends <paramref name="now"/>'s day, after which the memories loaded on it are
    /// no longer the ones "on this day". In local time, as <c>DateTimeOffset.Now</c> is: the date is
    /// read off <paramref name="now"/>'s clock and its midnight taken at the machine's own offset.
    /// Taken apart from the options so that it can be checked against fixed times.
    /// </summary>
    internal static DateTimeOffset ExpiryFor(DateTimeOffset now) => now.Date.AddDays(1);
}