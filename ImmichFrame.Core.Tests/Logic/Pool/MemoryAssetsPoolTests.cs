using NUnit.Framework;
using Moq;
using ImmichFrame.Core.Immich;
using ImmichFrame.Core.Immich.Client.Models;
using ImmichFrame.Core.Interfaces;
using ImmichFrame.Core.Logic.Pool;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using AssetResponseDto = ImmichFrame.Core.Models.AssetResponseDto;
using AssetTypeEnum = ImmichFrame.Core.Models.AssetTypeEnum;
using ExifResponseDto = ImmichFrame.Core.Models.ExifResponseDto;
using PersonResponseDto = ImmichFrame.Core.Models.PersonResponseDto;

namespace ImmichFrame.Core.Tests.Logic.Pool;

[TestFixture]
public class MemoryAssetsPoolTests
{
    private Mock<IImmichApi> _mockImmichApi;
    private Mock<IAccountSettings> _mockAccountSettings;
    private MemoryAssetsPool _memoryAssetsPool;

    [SetUp]
    public void Setup()
    {
        _mockImmichApi = new Mock<IImmichApi>();
        _mockAccountSettings = new Mock<IAccountSettings>();

        // One kind of memory, so that Immich is searched once. The tests of the other turn it on.
        ShowMemories(onThisDay: true, birthdays: false);

        _memoryAssetsPool = new MemoryAssetsPool(_mockImmichApi.Object, _mockAccountSettings.Object);
    }

    private List<AssetResponseDto> CreateSampleAssets(int count, bool withExif, int yearCreated, AssetTypeEnum assetType)
    {
        var assets = new List<AssetResponseDto>();
        for (int i = 0; i < count; i++)
        {
            var extension = assetType == AssetTypeEnum.Image ? "jpg" : "mp4";
            var asset = new AssetResponseDto
            {
                Id = Guid.NewGuid(),
                OriginalFileName = $"image{i}.{extension}",
                Type = assetType,
                ExifInfo = withExif ? new ExifResponseDto { DateTimeOriginal = new DateTime(yearCreated, 1, 1) } : null,
                People = new List<PersonResponseDto>()
            };
            assets.Add(asset);
        }
        return assets;
    }

    private List<ImmichMemory> CreateSampleImageMemories(int memoryCount, int assetsPerMemory, bool withExifInAssets, int memoryYear)
    {
        return CreateSampleMemories(memoryCount, assetsPerMemory, withExifInAssets, memoryYear, AssetTypeEnum.Image);
    }

    private List<ImmichMemory> CreateSampleVideoMemories(int memoryCount, int assetsPerMemory, bool withExifInAssets, int memoryYear)
    {
        return CreateSampleMemories(memoryCount, assetsPerMemory, withExifInAssets, memoryYear, AssetTypeEnum.Video);
    }
    private List<ImmichMemory> CreateSampleMemories(int memoryCount, int assetsPerMemory, bool withExifInAssets, int memoryYear, AssetTypeEnum assetType)
    {
        var memories = new List<ImmichMemory>();
        for (int i = 0; i < memoryCount; i++)
        {
            memories.Add(new ImmichMemory(MemoryType.On_this_day, memoryYear, CreateSampleAssets(assetsPerMemory, withExifInAssets, memoryYear, assetType)));
        }
        return memories;
    }

    [Test]
    public async Task LoadAssets_CallsSearchMemoriesAsync()
    {
        // Arrange
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ImmichMemory>());

        // Act
        // Access protected method via reflection for testing, or make it internal/public if design allows
        // For now, we assume LoadAssets is implicitly called by a public method of CachingApiAssetsPool (e.g. GetAsset)
        // Let's simulate this by calling a method that would trigger LoadAssets if cache is empty.
        // Since LoadAssets is protected, we'll test its effects via GetAsset.
        // We need to ensure the cache is empty or expired for LoadAssets to be called.
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None); // This should trigger LoadAssets

        // Assert
        _mockImmichApi.Verify(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestCase(true, true, MemoryType.On_this_day, MemoryType.Birthday, TestName = "LoadAssets_BothKindsOfMemoryShown_SearchesTodayForEach")]
    [TestCase(true, false, MemoryType.On_this_day, TestName = "LoadAssets_OnlyOnThisDayShown_SearchesTodayForItAlone")]
    [TestCase(false, true, MemoryType.Birthday, TestName = "LoadAssets_OnlyBirthdaysShown_SearchesTodayForThemAlone")]
    [TestCase(false, false, TestName = "LoadAssets_NeitherKindOfMemoryShown_SearchesForNeither")]
    public async Task LoadAssets_SearchesTodayForTheKindsOfMemoryShown(bool onThisDay, bool birthdays, params MemoryType[] expected)
    {
        // Arrange
        ShowMemories(onThisDay, birthdays);
        var searches = new List<(DateOnly Day, MemoryType Type)>();
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .Callback<DateOnly, MemoryType, CancellationToken>((day, type, _) => searches.Add((day, type)))
            .ReturnsAsync(new List<ImmichMemory>());
        var before = DateOnly.FromDateTime(DateTime.Now);

        // Act
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None);

        // Assert - Immich works out which memories are "on this day" from the date it is given, which a
        // run that straddles midnight may see either side of
        Assert.Multiple(() =>
        {
            Assert.That(searches.Select(search => search.Type), Is.EquivalentTo(expected));
            Assert.That(searches.Select(search => search.Day), Has.All.EqualTo(before).Or.All.EqualTo(DateOnly.FromDateTime(DateTime.Now)));
        });
    }

    /// <summary>
    /// A birthday's year is the year the person was born. Counted from that, every photo of them would
    /// be as old as they are. Each is dated by its own local date instead, as are those of a memory
    /// Immich gives no year for.
    /// </summary>
    [TestCase(MemoryType.Birthday, 40, TestName = "LoadAssets_BirthdayMemory_CountsTheYearsSinceEachPhotoWasTaken")]
    [TestCase(MemoryType.On_this_day, null, TestName = "LoadAssets_MemoryWithoutAYear_CountsTheYearsSinceEachPhotoWasTaken")]
    public async Task LoadAssets_MemoryNotOfItsPhotosYear_CountsTheYearsSinceEachPhotoWasTaken(MemoryType type, int? memoryYearsAgo)
    {
        // Arrange
        ShowMemories(onThisDay: type == MemoryType.On_this_day, birthdays: type == MemoryType.Birthday);
        var thisYear = DateTime.Now.Year;
        var lastYears = Remembered();
        var older = Remembered();
        lastYears.LocalDateTime = new DateTimeOffset(thisYear - 1, 6, 10, 12, 0, 0, TimeSpan.Zero);
        older.LocalDateTime = new DateTimeOffset(thisYear - 5, 6, 10, 12, 0, 0, TimeSpan.Zero);
        ImmichRemembers(type, thisYear - memoryYearsAgo, lastYears, older);

        // Act
        await AllShown();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(lastYears.ExifInfo!.Description, Is.EqualTo("1 year ago"));
            Assert.That(older.ExifInfo!.Description, Is.EqualTo("5 years ago"));
        });
    }

    /// <summary>
    /// A photo of a person taken on one of their birthdays is in both of the day's memories, and each
    /// search answers with a copy of it.
    /// </summary>
    [Test]
    public async Task GetAssets_PhotoInBothKindsOfMemory_IsCountedAndShownOnce()
    {
        // Arrange
        ShowMemories(onThisDay: true, birthdays: true);
        var photo = Remembered();
        var sameAgain = Remembered();
        sameAgain.Id = photo.Id;
        ImmichRemembers(MemoryType.On_this_day, DateTime.Now.Year - 2, photo);
        ImmichRemembers(MemoryType.Birthday, DateTime.Now.Year - 40, sameAgain);

        // Act
        var count = await _memoryAssetsPool.GetAssetCount(CancellationToken.None);
        var shown = await AllShown();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(shown.Select(asset => asset.Id), Is.EqualTo(new[] { photo.Id }));
        });
    }

    /// <summary>
    /// A search that fails is not taken for a kind of memory there is none of, whatever Immich found
    /// wrong with it: what loads is kept until midnight, so that kind would be missing all day. The
    /// request fails instead, and the next one searches again.
    /// </summary>
    [TestCase(MemoryType.On_this_day, MemoryType.Birthday, TestName = "GetAssets_OnThisDaySearchFails_FailsAndSearchesAgainNextTime")]
    [TestCase(MemoryType.Birthday, MemoryType.On_this_day, TestName = "GetAssets_BirthdaySearchFails_FailsAndSearchesAgainNextTime")]
    public async Task GetAssets_SearchForOneKindOfMemoryFails_FailsAndSearchesAgainNextTime(MemoryType failing, MemoryType answered)
    {
        // Arrange - Immich's answer to a kind of memory it does not know, and an ordinary one after it
        ShowMemories(onThisDay: true, birthdays: true);
        var fromAnswered = Remembered();
        var fromFailing = Remembered();
        ImmichRemembers(answered, DateTime.Now.Year - 2, fromAnswered);
        _mockImmichApi.SetupSequence(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), failing, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ImmichApiException("GET /memories", 400, """{"message":"Validation failed","errors":[{"path":["type"]}]}"""))
            .ReturnsAsync(new List<ImmichMemory> { new(failing, DateTime.Now.Year - 2, [fromFailing]) });

        // Act
        var thrown = Assert.ThrowsAsync<ImmichApiException>(AllShown);
        var shownNextTime = await AllShown();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.StatusCode, Is.EqualTo(400));
            Assert.That(shownNextTime, Is.EquivalentTo(new[] { fromAnswered, fromFailing }));
        });
    }

    [Test]
    public async Task LoadAssets_VideosNotShown_DoesNotFetchAssetInfoForAVideo()
    {
        // Arrange - a video without ExifInfo, which would be fetched only for the account's filters
        // to drop the video afterwards
        var memories = CreateSampleVideoMemories(1, 1, false, DateTime.Now.Year - 2);

        _mockAccountSettings.Setup(x => x.ShowVideos).Returns(false);
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);
        _mockImmichApi.Setup(x => x.GetAssetInfoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssetResponseDto { Id = Guid.NewGuid(), ExifInfo = new ExifResponseDto(), People = new List<PersonResponseDto>() });

        // Act
        var result = await _memoryAssetsPool.GetAssets(1, CancellationToken.None);

        // Assert
        Assert.That(result, Is.Empty);
        _mockImmichApi.Verify(x => x.GetAssetInfoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task LoadAssets_FetchesAssetInfo_WhenExifInfoIsNull()
    {
        // Arrange
        var memoryYear = DateTime.Now.Year - 2;
        var memories = CreateSampleImageMemories(1, 1, false, memoryYear); // Asset without ExifInfo
        var assetId = memories[0].Assets.First().Id;

        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);
        _mockImmichApi.Setup(x => x.GetAssetInfoAsync(assetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssetResponseDto { Id = assetId, ExifInfo = new ExifResponseDto { DateTimeOriginal = new DateTime(memoryYear, 1, 1) }, People = new List<PersonResponseDto>() });

        // Act
        var resultAsset = (await _memoryAssetsPool.GetAssets(1, CancellationToken.None)).First(); // Triggers LoadAssets

        // Assert
        _mockImmichApi.Verify(x => x.GetAssetInfoAsync(assetId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(resultAsset.ExifInfo, Is.Not.Null);
        Assert.That(resultAsset.ExifInfo.Description, Is.EqualTo("2 years ago"));
    }

    [Test]
    public async Task LoadAssets_SetsDescription_WhenAssetInfoHasNoExifInfo()
    {
        // Arrange
        var memoryYear = DateTime.Now.Year - 2;
        var memories = CreateSampleImageMemories(1, 1, false, memoryYear); // Asset without ExifInfo
        var assetId = memories[0].Assets.First().Id;

        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);
        // ExifInfo is optional in the Immich API, so the full asset info can lack it too
        _mockImmichApi.Setup(x => x.GetAssetInfoAsync(assetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssetResponseDto { Id = assetId, ExifInfo = null });

        // Act
        var resultAsset = (await _memoryAssetsPool.GetAssets(1, CancellationToken.None)).First(); // Triggers LoadAssets

        // Assert
        Assert.That(resultAsset.ExifInfo, Is.Not.Null);
        Assert.That(resultAsset.ExifInfo.Description, Is.EqualTo("2 years ago"));
    }

    [Test]
    public async Task LoadAssets_DoesNotFetchAssetInfo_WhenExifInfoIsPresent()
    {
        // Arrange
        var memoryYear = DateTime.Now.Year - 1;
        var memories = CreateSampleImageMemories(1, 1, true, memoryYear); // Asset with ExifInfo
        var assetId = memories[0].Assets.First().Id;

        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories);

        // Act
        var resultAsset = (await _memoryAssetsPool.GetAssets(1, CancellationToken.None)).First(); // Triggers LoadAssets

        // Assert
        _mockImmichApi.Verify(x => x.GetAssetInfoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.That(resultAsset.ExifInfo, Is.Not.Null);
        Assert.That(resultAsset.ExifInfo.Description, Is.EqualTo("1 year ago"));
    }

    [Test]
    public async Task LoadAssets_CorrectlyFormatsDescription_YearsAgo()
    {
        // Arrange
        var currentYear = DateTime.Now.Year;
        var testCases = new[]
        {
            new { year = currentYear - 1, expectedDesc = "1 year ago" },
            new { year = currentYear - 5, expectedDesc = "5 years ago" },
            new { year = currentYear, expectedDesc = "0 years ago" } // Or "This year" depending on desired logic, current is "0 years ago"
        };

        foreach (var tc in testCases)
        {
            var memories = CreateSampleImageMemories(1, 1, true, tc.year);
            memories[0].Assets.First().ExifInfo!.DateTimeOriginal = new DateTime(tc.year, 1, 1); // Ensure Exif has the year

            _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memories);

            _memoryAssetsPool = new MemoryAssetsPool(_mockImmichApi.Object, _mockAccountSettings.Object);


            // Act
            var resultAsset = (await _memoryAssetsPool.GetAssets(1, CancellationToken.None)).First(); // Triggers LoadAssets

            // Assert
            Assert.That(resultAsset.ExifInfo, Is.Not.Null);
            Assert.That(resultAsset.ExifInfo.Description, Is.EqualTo(tc.expectedDesc), $"Failed for year {tc.year}");
        }
    }

    [Test]
    public async Task LoadAssets_AggregatesAssetsFromMultipleMemories()
    {
        var imageMemoriesCount = 2;
        var videoMemoriesCount = 2;
        var assetsPerMemory = 2;

        // Arrange
        var memoryYear = DateTime.Now.Year - 3;
        var memories = CreateSampleImageMemories(imageMemoriesCount, assetsPerMemory, true, memoryYear); // 2 memories, 2 assets each
        memories.AddRange(CreateSampleVideoMemories(videoMemoriesCount, assetsPerMemory, true, memoryYear)); // 2 video memories, 2 assets each

        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories).Verifiable(Times.Once);

        // Act
        // We will rely on the fact that the factory in GetFromCacheAsync is called, and it returns the list.
        // The count can be indirectly verified if we could access the pool's internal list after LoadAssets.

        // Let's refine the test to ensure LoadAssets returns the correct number of assets.
        // We need a way to inspect the result of LoadAssets directly.
        // We can make LoadAssets internal and use InternalsVisibleTo, or use reflection.
        // Or, we can rely on the setup of GetFromCacheAsync to capture the factory's result.
        var loadedAssets = await _memoryAssetsPool.GetAssets(memories.Count * assetsPerMemory, CancellationToken.None); // Trigger load

        // Assert
        Assert.That(loadedAssets, Is.Not.Null);
        Assert.That(loadedAssets.All(x => x.Type == AssetTypeEnum.Image), Is.True);
        Assert.That(loadedAssets.Count(), Is.EqualTo(4)); // 2 memories * 2 assets
        _mockImmichApi.VerifyAll();

    }

    [Test]
    public async Task LoadAssets_AggregatesAssetsFromMultipleMemories_WithVideo()
    {
        var imageMemoriesCount = 2;
        var videoMemoriesCount = 2;
        var assetsPerMemory = 2;

        // Arrange
        var memoryYear = DateTime.Now.Year - 3;
        var memories = CreateSampleImageMemories(imageMemoriesCount, assetsPerMemory, true, memoryYear); // 2 memories, 2 assets each
        memories.AddRange(CreateSampleVideoMemories(videoMemoriesCount, assetsPerMemory, true, memoryYear)); // 2 video memories, 2 assets each

        _mockAccountSettings.Setup(x => x.ShowVideos).Returns(true);
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(memories).Verifiable(Times.Once);

        // Act
        // We will rely on the fact that the factory in GetFromCacheAsync is called, and it returns the list.
        // The count can be indirectly verified if we could access the pool's internal list after LoadAssets.

        // Let's refine the test to ensure LoadAssets returns the correct number of assets.
        // We need a way to inspect the result of LoadAssets directly.
        // We can make LoadAssets internal and use InternalsVisibleTo, or use reflection.
        // Or, we can rely on the setup of GetFromCacheAsync to capture the factory's result.
        var loadedAssets = await _memoryAssetsPool.GetAssets(memories.Count * assetsPerMemory, CancellationToken.None); // Trigger load

        // Assert
        Assert.That(loadedAssets, Is.Not.Null);
        Assert.That(loadedAssets.Count(), Is.EqualTo(8)); // 4 memories * 2 assets
        _mockImmichApi.VerifyAll();

    }

    [TestCase("12:00:00", TestName = "ExpiryFor_MidDay_IsTheMidnightEndingThatDay")]
    [TestCase("23:59:59.9999999", TestName = "ExpiryFor_JustBeforeMidnight_IsThatMidnight")]
    [TestCase("00:00:00", TestName = "ExpiryFor_ExactlyMidnight_IsAFullDayLater")]
    public void ExpiryFor_TimeOfDay_IsTheMidnightEndingThatDay(TimeSpan timeOfDay)
    {
        // Arrange - a local time, as DateTimeOffset.Now gives one. The memories Immich finds are the
        // ones "on this day", so they are good until the day is out: not past already, not for a
        // moment, and not for a year
        var now = new DateTimeOffset(new DateTime(2026, 6, 10) + timeOfDay);

        // Act
        var expiry = DailyApiCache.ExpiryFor(now);

        // Assert - local midnight between the 10th and the 11th
        Assert.That(expiry, Is.EqualTo(new DateTimeOffset(new DateTime(2026, 6, 11))));
    }

    [Test]
    public async Task GetAssets_AgainTheSameDay_DoesNotSearchTheMemoriesAgain()
    {
        // Arrange - through the pool's own DailyApiCache, so that it is the expiry it actually sets
        // that is tested. A run that straddles midnight would rightly search twice.
        Assume.That(DateTime.Now.TimeOfDay, Is.LessThan(new TimeSpan(23, 59, 50)),
            "too close to midnight, when the day's memories rightly expire");
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateSampleImageMemories(1, 1, true, DateTime.Now.Year - 1));

        // Act - the second request comes long after an entry made for a millisecond would have lapsed
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None);
        await Task.Delay(50);
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None);

        // Assert - the day's memories were held rather than searched for on every request
        _mockImmichApi.Verify(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // The rest of an account's photos are filtered by Immich's search, which its memories do not come
    // from, so the pool holds them to the account's settings itself. Each test below turns one setting
    // on, and checks that it leaves out what it should and keeps the rest.

    [Test]
    public async Task GetAssets_MemoryNeitherImageNorVideo_IsLeftOut()
    {
        // Arrange - videos are shown, so it is the kind of asset that is refused, not that it is a video
        _mockAccountSettings.SetupGet(s => s.ShowVideos).Returns(true);
        var image = Remembered();
        var video = Remembered(AssetTypeEnum.Video);
        ImmichRemembers(image, video, Remembered(AssetTypeEnum.Audio), Remembered(AssetTypeEnum.Other));

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EquivalentTo(new[] { image, video }));
    }

    [TestCase(false, TestName = "GetAssets_ArchivedMemoryWithShowArchivedOff_IsLeftOut")]
    [TestCase(true, TestName = "GetAssets_ArchivedMemoryWithShowArchivedOn_IsShown")]
    public async Task GetAssets_ArchivedMemory_IsShownOnlyWithShowArchived(bool showArchived)
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.ShowArchived).Returns(showArchived);
        var inTimeline = Remembered();
        var archived = Remembered(archived: true);
        ImmichRemembers(inTimeline, archived);

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EquivalentTo(showArchived ? new[] { inTimeline, archived } : new[] { inTimeline }));
    }

    /// <summary>
    /// Both ends of the date range are inclusive, as they are for the search: a memory taken at the very
    /// moment ImagesFromDate or ImagesUntilDate names is shown. One taken a tick outside it is not,
    /// which shows the filter ran.
    /// </summary>
    [TestCase(nameof(IAccountSettings.ImagesFromDate), -1, TestName = "GetAssets_MemoryTakenAtImagesFromDate_IsShown")]
    [TestCase(nameof(IAccountSettings.ImagesUntilDate), 1, TestName = "GetAssets_MemoryTakenAtImagesUntilDate_IsShown")]
    public async Task GetAssets_MemoryTakenAtEitherEndOfTheRange_IsShown(string end, int ticksOutside)
    {
        // Arrange
        var boundary = new DateTime(2024, 6, 1, 12, 0, 0);
        if (end == nameof(IAccountSettings.ImagesFromDate))
            _mockAccountSettings.SetupGet(s => s.ImagesFromDate).Returns(boundary);
        else
            _mockAccountSettings.SetupGet(s => s.ImagesUntilDate).Returns(boundary);

        var atTheEnd = Remembered(taken: boundary);
        ImmichRemembers(atTheEnd, Remembered(taken: boundary.AddTicks(ticksOutside)));

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EqualTo(new[] { atTheEnd }));
    }

    [Test]
    public async Task GetAssets_MemoryTakenBeforeImagesFromDays_IsLeftOut()
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.ImagesFromDays).Returns(7);
        var recent = Remembered(taken: DateTime.Today.AddDays(-6));
        ImmichRemembers(recent, Remembered(taken: DateTime.Today.AddDays(-8)));

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EqualTo(new[] { recent }));
    }

    [Test]
    public async Task GetAssets_Rating_ShowsMemoriesRatedAtLeastThat()
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.Rating).Returns(3);
        var ratedThree = Remembered(rating: 3);
        var ratedFive = Remembered(rating: 5);
        ImmichRemembers(Remembered(rating: null), Remembered(rating: 2), ratedThree, ratedFive);

        // Act
        var shown = await AllShown();

        // Assert - read as the search reads it: at least the rating, which no unrated memory meets
        Assert.That(shown, Is.EquivalentTo(new[] { ratedThree, ratedFive }));
    }

    [Test]
    public async Task GetAssets_MemoryInAnExcludedAlbum_IsLeftOut()
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.ExcludedAlbums).Returns([Guid.NewGuid()]);
        var kept = Remembered();
        var excluded = Remembered();
        ImmichRemembers(kept, excluded);
        ExcludedAlbumsHold(excluded.Id);

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EqualTo(new[] { kept }));
    }

    /// <summary>
    /// The excluded albums are searched for through the search's filter and paged through by its
    /// cursor - not by the page number and album ids Immich deprecated in 3.2.0 - in each visibility
    /// the account shows a memory in, so an archived memory in an excluded album is found as well.
    /// </summary>
    [Test]
    public async Task GetAssets_ExcludedAlbumsLargerThanAPage_AreSearchedPageByPageByCursor()
    {
        // Arrange
        var excludedAlbums = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        _mockAccountSettings.SetupGet(s => s.ExcludedAlbums).Returns(excludedAlbums);
        _mockAccountSettings.SetupGet(s => s.ShowArchived).Returns(true);
        var onFirstPage = Remembered(archived: true);
        var onSecondPage = Remembered();
        var kept = Remembered();
        ImmichRemembers(onFirstPage, onSecondPage, kept);

        var searches = new List<MetadataSearchDto>();
        _mockImmichApi.Setup(x => x.SearchAssetIdsAsync(It.IsAny<MetadataSearchDto>(), It.IsAny<CancellationToken>()))
            .Callback<MetadataSearchDto, CancellationToken>((search, _) => searches.Add(search))
            .ReturnsAsync((MetadataSearchDto search, CancellationToken _) =>
                search.Cursor == null ? SearchPage("page-2", onFirstPage.Id) : SearchPage(null, onSecondPage.Id));

        // Act
        var shown = await AllShown();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.EqualTo(new[] { kept }));
            Assert.That(searches.Select(search => search.Cursor), Is.EqualTo(new[] { null, "page-2" }));
            Assert.That(searches.Select(search => search.Size), Has.All.EqualTo(1000));
            Assert.That(searches.Select(search => search.Filter!.AlbumIds!.Any), Has.All.EquivalentTo(excludedAlbums));
            Assert.That(searches.Select(search => search.Filter!.Visibility!.In),
                Has.All.EquivalentTo(new[] { AssetVisibility.Timeline, AssetVisibility.Archive }));
            Assert.That(searches.Select(SentFields), Has.All.SubsetOf(new[] { "filter", "cursor", "size" }),
                "sent with a field other than the filter, the cursor and the page size");
        });
    }

    /// <summary>
    /// A server that hands back the very cursor it was sent would have the excluded albums paged
    /// through forever, and every frame request waits on that load. It ends at the repeat instead,
    /// with the ids both pages held.
    /// </summary>
    [Test]
    public async Task GetAssets_ExcludedAlbumsSearchRepeatsACursor_EndsWithTheIdsFound()
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.ExcludedAlbums).Returns([Guid.NewGuid()]);
        var onFirstPage = Remembered();
        var onRepeatingPage = Remembered();
        var kept = Remembered();
        ImmichRemembers(onFirstPage, onRepeatingPage, kept);

        // Repeats the cursor only so often, so that a load that pages on past the repeat fails this
        // test rather than hanging it
        var searches = new List<MetadataSearchDto>();
        _mockImmichApi.Setup(x => x.SearchAssetIdsAsync(It.IsAny<MetadataSearchDto>(), It.IsAny<CancellationToken>()))
            .Callback<MetadataSearchDto, CancellationToken>((search, _) => searches.Add(search))
            .ReturnsAsync((MetadataSearchDto search, CancellationToken _) =>
                search.Cursor == null ? SearchPage("page-2", onFirstPage.Id)
                : searches.Count < 10 ? SearchPage("page-2", onRepeatingPage.Id)
                : SearchPage(null));

        // Act
        var shown = await AllShown();

        // Assert - what both pages held is excluded, and nothing was searched for past the repeat
        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.EqualTo(new[] { kept }));
            Assert.That(searches.Select(search => search.Cursor), Is.EqualTo(new[] { null, "page-2" }));
        });
    }

    [TestCase(false, TestName = "GetAssets_NullExcludedAlbums_DoesNotSearchForThem")]
    [TestCase(true, TestName = "GetAssets_EmptyExcludedAlbums_DoesNotSearchForThem")]
    public async Task GetAssets_NoExcludedAlbums_DoesNotSearchForThem(bool emptyList)
    {
        // Arrange
        _mockAccountSettings.SetupGet(s => s.ExcludedAlbums).Returns(emptyList ? new List<Guid>() : null!);
        var memory = Remembered();
        ImmichRemembers(memory);

        // Act
        var shown = await AllShown();

        // Assert
        Assert.That(shown, Is.EqualTo(new[] { memory }));
        _mockImmichApi.Verify(x => x.SearchAssetIdsAsync(It.IsAny<MetadataSearchDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task GetAssets_AgainTheSameDay_DoesNotSearchTheExcludedAlbumsAgain()
    {
        // Arrange - as for the memories themselves, a run that straddles midnight would rightly search twice
        Assume.That(DateTime.Now.TimeOfDay, Is.LessThan(new TimeSpan(23, 59, 50)),
            "too close to midnight, when the day's memories rightly expire");
        _mockAccountSettings.SetupGet(s => s.ExcludedAlbums).Returns([Guid.NewGuid()]);
        ImmichRemembers(Remembered());
        ExcludedAlbumsHold();

        // Act
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None);
        await Task.Delay(50);
        await _memoryAssetsPool.GetAssets(1, CancellationToken.None);

        // Assert - searched once for the day, and without a request's token, being shared by every request
        _mockImmichApi.Verify(x => x.SearchAssetIdsAsync(It.IsAny<MetadataSearchDto>(), CancellationToken.None), Times.Once);
    }

    // A memory asset with its info already at hand, taken on the given date or else on a fixed one.
    private static AssetResponseDto Remembered(AssetTypeEnum type = AssetTypeEnum.Image, DateTime? taken = null, int? rating = null, bool archived = false) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        IsArchived = archived,
        ExifInfo = new ExifResponseDto { DateTimeOriginal = taken ?? new DateTime(2020, 1, 1), Rating = rating },
        People = new List<PersonResponseDto>()
    };

    private void ShowMemories(bool onThisDay, bool birthdays)
    {
        _mockAccountSettings.SetupGet(s => s.ShowOnThisDayMemories).Returns(onThisDay);
        _mockAccountSettings.SetupGet(s => s.ShowBirthdayMemories).Returns(birthdays);
    }

    // Has Immich find one memory today, holding exactly these assets.
    private void ImmichRemembers(params AssetResponseDto[] assets) =>
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), It.IsAny<MemoryType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ImmichMemory> { new(MemoryType.On_this_day, DateTime.Now.Year - 2, assets) });

    // Has Immich find one memory of this kind today, whatever it finds of the other.
    private void ImmichRemembers(MemoryType type, int? year, params AssetResponseDto[] assets) =>
        _mockImmichApi.Setup(x => x.SearchMemoriesAsync(It.IsAny<DateOnly>(), type, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ImmichMemory> { new(type, year, assets) });

    // Has Immich find exactly these assets in the excluded albums, on a single page.
    private void ExcludedAlbumsHold(params Guid[] assetIds) =>
        _mockImmichApi.Setup(x => x.SearchAssetIdsAsync(It.IsAny<MetadataSearchDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SearchPage(null, assetIds));

    private static ImmichAssetIdsPage SearchPage(string? nextCursor, params Guid[] assetIds) => new(assetIds, nextCursor);

    // Every memory the pool shows, asking for more than any test holds.
    private async Task<List<AssetResponseDto>> AllShown() =>
        (await _memoryAssetsPool.GetAssets(100, CancellationToken.None)).ToList();

    // The fields a search is sent with: a field left null is left out of the request.
    private static List<string> SentFields(MetadataSearchDto search)
    {
        using var sent = JsonDocument.Parse(FixtureHelpers.SentJson(search));
        return sent.RootElement.EnumerateObject().Select(property => property.Name).ToList();
    }
}
