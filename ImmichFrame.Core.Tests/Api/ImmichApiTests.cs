using System.IO.Pipelines;
using System.Net;
using System.Text;
using ImmichFrame.Core.Immich;
using ImmichFrame.Core.Immich.Client.Models;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using AssetTypeEnum = ImmichFrame.Core.Models.AssetTypeEnum;

namespace ImmichFrame.Core.Tests.Api;

[TestFixture]
public class ImmichApiTests
{
    private const string Server = "https://immich.example.com";

    // Turns a hang into a failure rather than a stalled run.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private Mock<HttpMessageHandler> _immich;
    private List<Uri> _requested;

    [SetUp]
    public void Setup()
    {
        _requested = [];

        // One answer for both endpoints: a server version is valid JSON for the one, and any 200 is a
        // playable body for the other.
        _immich = new Mock<HttpMessageHandler>();
        _immich.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => _requested.Add(request.RequestUri!))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "major": 1, "minor": 131, "patch": 0, "prerelease": null }""")
            });
    }

    // A trailing slash is an ordinary way to write a server URL, and "//api/..." is a 404 from Immich
    // itself - only a reverse proxy that merges slashes, as nginx does by default, hides it.
    [TestCase("https://immich.example.com", "/api/server/version")]
    [TestCase("https://immich.example.com/", "/api/server/version")]
    [TestCase("https://example.com/immich/", "/immich/api/server/version")]
    // A server named by a host that is not ASCII, which goes in the URL by the name it was given
    [TestCase("https://fotos.münchen.example", "/api/server/version")]
    public async Task GetServerVersionAsync_AnyServerUrl_RequestsTheApiWithSingleSlashes(string serverUrl, string expectedPath)
    {
        // Arrange
        using var client = new HttpClient(_immich.Object);
        var api = new ImmichApi(serverUrl, client);

        // Act
        await api.GetServerVersionAsync();

        // Assert
        Assert.That(_requested.Single().AbsolutePath, Is.EqualTo(expectedPath));
    }

    [TestCase("https://immich.example.com", "/api/assets/{0}/video/playback")]
    [TestCase("https://immich.example.com/", "/api/assets/{0}/video/playback")]
    [TestCase("https://example.com/immich/", "/immich/api/assets/{0}/video/playback")]
    public async Task PlayAssetVideoAsync_AnyServerUrl_RequestsTheApiWithSingleSlashes(string serverUrl, string expectedPath)
    {
        // Arrange
        var id = Guid.NewGuid();
        using var client = new HttpClient(_immich.Object);
        var api = new ImmichApi(serverUrl, client);

        // Act
        using var video = await api.PlayAssetVideoAsync(id, "bytes=0-");

        // Assert
        Assert.That(_requested.Single().AbsolutePath, Is.EqualTo(string.Format(expectedPath, id)));
    }

    [Test]
    public void PlayAssetVideoAsync_ErrorStatus_ThrowsAndDisposesTheResponse()
    {
        // Arrange
        var body = new TrackedBody();
        ImmichAnswers(HttpStatusCode.InternalServerError, body);
        using var client = new HttpClient(_immich.Object);
        var api = new ImmichApi("https://immich.example.com", client);

        // Act
        var thrown = Assert.ThrowsAsync<ImmichApiException>(() => api.PlayAssetVideoAsync(Guid.NewGuid(), "bytes=0-"));

        // Assert - no ImmichFileResponse is handed back to dispose the response, so it is let go of here
        Assert.Multiple(() =>
        {
            Assert.That(thrown.StatusCode, Is.EqualTo(500));
            Assert.That(body.Disposed, Is.True);
        });
    }

    /// <summary>
    /// A body can fail as it is read - the connection dropped partway through it. Whatever the
    /// status, nothing is handed back to dispose the response then either, and the response was
    /// left holding its connection until the garbage collector came for it.
    /// </summary>
    [TestCase(HttpStatusCode.OK)]
    [TestCase(HttpStatusCode.PartialContent)]
    [TestCase(HttpStatusCode.InternalServerError)]
    public void PlayAssetVideoAsync_BodyCannotBeRead_DisposesTheResponse(HttpStatusCode status)
    {
        // Arrange
        var body = new TrackedBody(readFailure: new HttpRequestException("The response ended prematurely."));
        ImmichAnswers(status, body);
        using var client = new HttpClient(_immich.Object);
        var api = new ImmichApi("https://immich.example.com", client);

        // Act
        Assert.ThrowsAsync<HttpRequestException>(() => api.PlayAssetVideoAsync(Guid.NewGuid(), "bytes=0-"));

        // Assert
        Assert.That(body.Disposed, Is.True);
    }

    /// <summary>
    /// A video plays while the rest of it is still on its way, rather than once all of it is held here.
    /// </summary>
    [Test]
    public async Task PlayAssetVideoAsync_BodyStillOnItsWay_IsHandedBackAlready()
    {
        // Arrange - the headers are in, and nothing of the body is
        var body = new Pipe();
        ImmichAnswers(HttpStatusCode.OK, new StreamContent(body.Reader.AsStream()));
        using var client = new HttpClient(_immich.Object);

        // Act
        using var video = await new ImmichApi(Server, client).PlayAssetVideoAsync(Guid.NewGuid()).WaitAsync(WaitLimit);
        await body.Writer.WriteAsync("video"u8.ToArray());
        await body.Writer.CompleteAsync();

        // Assert
        using var played = new MemoryStream();
        await video.Stream.CopyToAsync(played).WaitAsync(WaitLimit);
        Assert.That(played.ToArray(), Is.EqualTo("video"u8.ToArray()));
    }

    /// <summary>
    /// The headers are handed on as Immich wrote them - parameters and all, and a Content-Type that is
    /// not even one - for the controllers to decide what of them a frame is told.
    /// </summary>
    [TestCase("video/mp4; codecs=\"avc1\"")]
    [TestCase("not a content type")]
    public async Task PlayAssetVideoAsync_PartOfAVideo_CarriesTheHeadersImmichSent(string contentType)
    {
        // Arrange
        var body = new ByteArrayContent([1, 2]);
        body.Headers.TryAddWithoutValidation("Content-Type", contentType);
        body.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-1/100");
        ImmichAnswers(HttpStatusCode.PartialContent, body);
        using var client = new HttpClient(_immich.Object);

        // Act
        using var video = await new ImmichApi(Server, client).PlayAssetVideoAsync(Guid.NewGuid(), "bytes=0-1");

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(video.StatusCode, Is.EqualTo(206));
            Assert.That(video.ContentType, Is.EqualTo(contentType));
            Assert.That(video.ContentRange, Is.EqualTo("bytes 0-1/100"));
            Assert.That(video.ContentLength, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task GetAssetPreviewAsync_AsksForThePreviewWithImmichsEdits()
    {
        // Arrange
        var id = Guid.NewGuid();
        using var client = new HttpClient(_immich.Object);

        // Act
        using var preview = await new ImmichApi(Server, client).GetAssetPreviewAsync(id);

        // Assert
        Assert.That(_requested.Single().PathAndQuery, Is.EqualTo($"/api/assets/{id}/thumbnail?edited=true&size=preview"));
    }

    [Test]
    public async Task GetPeopleAsync_AsksForThatPageOfThePeopleNotHidden()
    {
        // Arrange
        ImmichAnswers("""{"people":[],"total":0,"hidden":0}""");
        using var client = new HttpClient(_immich.Object);

        // Act
        await new ImmichApi(Server, client).GetPeopleAsync(page: 2, size: 500);

        // Assert
        Assert.That(_requested.Single().PathAndQuery, Is.EqualTo("/api/people?page=2&size=500&withHidden=false"));
    }

    /// <summary>
    /// The day is one of Immich's calendar whatever the culture's own is: under a Thai one, whose years
    /// are counted from the Buddha's death, 2026 is 2569.
    /// </summary>
    [Test]
    [SetCulture("th-TH")]
    public async Task SearchMemoriesAsync_AnyCulture_AsksForTheDayAndTheKindOfMemory()
    {
        // Arrange
        ImmichAnswers("[]");
        using var client = new HttpClient(_immich.Object);

        // Act
        await new ImmichApi(Server, client).SearchMemoriesAsync(new DateOnly(2026, 6, 1), MemoryType.On_this_day);

        // Assert
        Assert.That(_requested.Single().PathAndQuery, Is.EqualTo("/api/memories?for=2026-06-01&type=on_this_day"));
    }

    /// <summary>
    /// A birthday's year is the year the person was born. What kind of memory it is has to come through
    /// for that to be told from the year its photos were taken, and so does the local date of each of
    /// them, which is what they are dated by instead.
    /// </summary>
    [Test]
    public async Task SearchMemoriesAsync_Birthday_IsReadWithItsKindAndItsPhotosOwnDates()
    {
        // Arrange - Immich writes a local date as though it were UTC, so its year is read as it stands
        ImmichAnswers($$$"""
            [{"id":"{{{Guid.NewGuid()}}}","type":"birthday","data":{"year":1985,"personId":"{{{Guid.NewGuid()}}}","personName":"Alex"},
              "assets":[{"id":"{{{Guid.NewGuid()}}}","type":"IMAGE","localDateTime":"2019-12-31T23:30:00.000Z"}]}]
            """);
        using var client = new HttpClient(_immich.Object);

        // Act
        var memories = await new ImmichApi(Server, client).SearchMemoriesAsync(new DateOnly(2026, 6, 1), MemoryType.Birthday);

        // Assert
        var memory = memories.Single();
        Assert.Multiple(() =>
        {
            Assert.That(_requested.Single().PathAndQuery, Is.EqualTo("/api/memories?for=2026-06-01&type=birthday"));
            Assert.That(memory.Type, Is.EqualTo(MemoryType.Birthday));
            Assert.That(memory.Year, Is.EqualTo(1985));
            Assert.That(memory.Assets.Single().LocalDateTime.Year, Is.EqualTo(2019));
        });
    }

    /// <summary>
    /// An Immich newer than the client answers with things it does not know, and one older leaves out
    /// things it does. Neither is a reason to fail an asset that has what is needed to show it.
    /// </summary>
    [Test]
    public async Task GetAssetInfoAsync_AnswerTheClientDoesNotFullyKnow_IsReadForWhatItDoes()
    {
        // Arrange - a type and a visibility there are not, a field there is not, and no other field at all
        var id = Guid.NewGuid();
        ImmichAnswers($$$"""{"id":"{{{id}}}","type":"HOLOGRAM","visibility":"elsewhere","brandNew":{"a":[1]},"exifInfo":{"brandNew":1,"city":"Bern"}}""");
        using var client = new HttpClient(_immich.Object);

        // Act
        var asset = await new ImmichApi(Server, client).GetAssetInfoAsync(id);

        // Assert - what it is not known to be is neither an image nor a video, and so not shown
        Assert.Multiple(() =>
        {
            Assert.That(asset.Id, Is.EqualTo(id));
            Assert.That(asset.Type, Is.EqualTo(AssetTypeEnum.Other));
            Assert.That(asset.ExifInfo!.City, Is.EqualTo("Bern"));
            Assert.That(asset.ExifInfo.Rating, Is.Null);
            Assert.That(asset.People, Is.Null);
            Assert.That(asset.OriginalFileName, Is.Empty);
        });
    }

    /// <summary>
    /// Immich's spec names no size for its integers, and the client's generator takes one without for a
    /// 32-bit one. The size of a video does not fit in it, and failed every search that found one.
    /// </summary>
    [Test]
    public async Task SearchRandomAsync_FileOverTwoGigabytes_IsRead()
    {
        // Arrange
        ImmichAnswers($$$"""[{"id":"{{{Guid.NewGuid()}}}","type":"VIDEO","exifInfo":{"fileSizeInByte":3221225472}}]""");
        using var client = new HttpClient(_immich.Object);

        // Act
        var assets = await new ImmichApi(Server, client).SearchRandomAsync(new RandomSearchDto());

        // Assert
        Assert.That(assets.Single().ExifInfo!.FileSizeInByte, Is.EqualTo(3221225472));
    }

    [Test]
    public async Task GetFacesAsync_FaceOfNoOneKnown_HasNoPerson()
    {
        // Arrange - Immich names the person of a face as null when there is none
        var assetId = Guid.NewGuid();
        ImmichAnswers($$$"""
            [{"id":"{{{Guid.NewGuid()}}}","boundingBoxX1":1,"boundingBoxX2":2,"boundingBoxY1":3,"boundingBoxY2":4,"imageWidth":100,"imageHeight":200,"person":null},
             {"id":"{{{Guid.NewGuid()}}}","boundingBoxX1":1,"boundingBoxX2":2,"boundingBoxY1":3,"boundingBoxY2":4,"imageWidth":100,"imageHeight":200,
              "person":{"id":"{{{Guid.NewGuid()}}}","name":"Alex","birthDate":"1990-05-17"}}]
            """);
        using var client = new HttpClient(_immich.Object);

        // Act
        var faces = await new ImmichApi(Server, client).GetFacesAsync(assetId);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(_requested.Single().PathAndQuery, Is.EqualTo($"/api/faces?id={assetId}"));
            Assert.That(faces.Select(face => face.Person?.Name), Is.EqualTo(new[] { null, "Alex" }));
            Assert.That(faces[1].Person!.BirthDate, Is.EqualTo(new DateOnly(1990, 5, 17)));
            Assert.That(faces[1].BoundingBoxY2, Is.EqualTo(4));
        });
    }

    /// <summary>
    /// Something other than Immich can answer in its place with a 200 - a login page, a proxy's own
    /// JSON. That is a failure naming what was asked for. Read for the little of Immich it holds, it was
    /// an account with nothing to show, with nothing said about why.
    /// </summary>
    [TestCase("<html><body>secret sign-in page</body></html>", TestName = "SearchRandomAsync_AnswerIsAPage_Throws")]
    [TestCase("", TestName = "SearchRandomAsync_AnswerIsEmpty_Throws")]
    [TestCase("""{"error":"secret"}""", TestName = "SearchRandomAsync_AnswerIsNotAList_Throws")]
    [TestCase("null", TestName = "SearchRandomAsync_AnswerIsNull_Throws")]
    [TestCase("""[{"type":"IMAGE","originalFileName":"secret.jpg"}]""", TestName = "SearchRandomAsync_AssetWithoutAnId_Throws")]
    [TestCase("""[{"id":"0f3c""", TestName = "SearchRandomAsync_AnswerIsCutShort_Throws")]
    [TestCase("""[{"id":"5b8f5e0e-7c0f-4f0f-8d1b-6f1d0f6f2f11","type":3}]""", TestName = "SearchRandomAsync_TypeIsANumber_Throws")]
    public void SearchRandomAsync_AnswerIsNotImmichs_ThrowsWithoutQuotingIt(string answer)
    {
        // Arrange
        ImmichAnswers(answer);
        using var client = new HttpClient(_immich.Object);

        // Act
        var thrown = Assert.ThrowsAsync<ImmichApiException>(() => new ImmichApi(Server, client).SearchRandomAsync(new RandomSearchDto()));

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.StatusCode, Is.EqualTo(200));
            Assert.That(thrown.Message, Is.EqualTo("Immich's response to POST /search/random could not be read."));
            Assert.That(thrown.ToString(), Does.Not.Contain("secret"));
        });
    }

    /// <summary>
    /// What a server answers an error with is its own to choose, and the message goes further than the
    /// log does. The log itself keeps the start of it, which is where Immich says which permission a key
    /// is missing - on one line, whatever the answer holds.
    /// </summary>
    [Test]
    public void AnyRequest_ErrorStatus_ThrowsWithTheAnswerInTheLogButNotInTheMessage()
    {
        // Arrange
        var answer = "Missing required permission: asset.read\nforged log line" + new string('x', 1000) + "THE-END";
        ImmichAnswers(HttpStatusCode.Forbidden, new StringContent(answer));
        using var client = new HttpClient(_immich.Object);

        // Act
        var thrown = Assert.ThrowsAsync<ImmichApiException>(() => new ImmichApi(Server, client).GetAllTagsAsync());

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.StatusCode, Is.EqualTo(403));
            Assert.That(thrown.Response, Is.EqualTo(answer));
            Assert.That(thrown.Message, Is.EqualTo("Immich returned HTTP 403 for GET /tags."));
            Assert.That(thrown.ToString(), Does.Contain("Missing required permission: asset.read").And.Not.Contain("THE-END"));
            Assert.That(thrown.ToString(), Does.Not.Contain("\nforged log line"));
        });
    }

    /// <summary>
    /// Each request goes out once, whatever comes back. Kiota's own sending answers a 401 that carries a
    /// claims challenge by sending the request again.
    /// </summary>
    [Test]
    public void AnyRequest_UnauthorizedWithAClaimsChallenge_IsNotSentAgain()
    {
        // Arrange
        _immich.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => _requested.Add(request.RequestUri!))
            .ReturnsAsync(() =>
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
                challenge.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Bearer realm=\"\", error=\"insufficient_claims\", claims=\"eyJhY2Nlc3NfdG9rZW4iOnt9fQ==\"");
                return challenge;
            });
        using var client = new HttpClient(_immich.Object);

        // Act
        var thrown = Assert.ThrowsAsync<ImmichApiException>(() => new ImmichApi(Server, client).GetServerVersionAsync());

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(thrown!.StatusCode, Is.EqualTo(401));
            Assert.That(_requested, Has.Count.EqualTo(1));
        });
    }

    private void ImmichAnswers(string json) =>
        _immich.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => _requested.Add(request.RequestUri!))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });

    private void ImmichAnswers(HttpStatusCode status, HttpContent body) =>
        _immich.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(status) { Content = body });

    /// <summary>
    /// A response body that records being disposed, which disposing the response it came in does,
    /// and that can fail as it is read.
    /// </summary>
    private sealed class TrackedBody(Exception? readFailure = null) : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            readFailure is null ? stream.WriteAsync("Internal Server Error"u8.ToArray()).AsTask() : Task.FromException(readFailure);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
