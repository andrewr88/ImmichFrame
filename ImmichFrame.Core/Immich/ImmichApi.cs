using System.Net;
using System.Text.Json;
using ImmichFrame.Core.Immich.Client;
using ImmichFrame.Core.Immich.Client.Models;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Http.HttpClientLibrary;
using Microsoft.Kiota.Serialization.Json;
using AlbumResponseDto = ImmichFrame.Core.Models.AlbumResponseDto;
using AssetFaceResponseDto = ImmichFrame.Core.Models.AssetFaceResponseDto;
using AssetResponseDto = ImmichFrame.Core.Models.AssetResponseDto;
using TagResponseDto = ImmichFrame.Core.Models.TagResponseDto;

namespace ImmichFrame.Core.Immich;

/// <summary>
/// <see cref="IImmichApi"/> on top of the Kiota-generated <see cref="ImmichApiClient"/>.
/// </summary>
/// <remarks>
/// Kiota builds each request - path, query, headers and body - and reads the JSON that comes back, but
/// it sends nothing: the request goes out from here, once, on the <see cref="HttpClient"/> this was
/// given, through that client's own handlers and no others. Kiota's sending would repeat a request that
/// was answered with a certain kind of 401, hold the whole of a JSON response in memory before reading
/// any of it, and lose the body of an error and the headers of a file.
/// </remarks>
public class ImmichApi : IImmichApi
{
    /// <summary>
    /// The server Kiota builds requests for, in place of the account's, which <see cref="SendAsync"/>
    /// puts back. Kiota percent-encodes the server's URL along with the rest, and that breaks a host name
    /// that is not ASCII - https://fotos.münchen.example - which is otherwise one like any other.
    /// </summary>
    private const string PlaceholderServer = "http://immich.invalid";

    private readonly HttpClient _httpClient;
    private readonly HttpClientRequestAdapter _requestBuilder;
    private readonly ImmichApiClient _client;

    public ImmichApi(string serverUrl, HttpClient httpClient)
    {
        // Trimmed, because a server URL written with a trailing slash is ordinary and "host/" +
        // "/api" sends every request to "//api/...", which Immich itself answers with a 404 - only a
        // reverse proxy that merges slashes, as nginx does by default, hides it. Null-tolerant, as the
        // settings can leave the URL out: that fails the account's requests, as any other URL that
        // leads nowhere does, rather than the frame that is being built around the account.
        BaseUrl = serverUrl?.TrimEnd('/') + "/api";
        _httpClient = httpClient;
        _requestBuilder = new HttpClientRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: httpClient)
        {
            BaseUrl = PlaceholderServer
        };
        _client = new ImmichApiClient(_requestBuilder);
    }

    public string BaseUrl { get; }

    public Task<ImmichServerVersion> GetServerVersionAsync(CancellationToken ct = default) =>
        GetObjectAsync(_client.Server.Version.ToGetRequestInformation(),
            ServerVersionResponseDto.CreateFromDiscriminatorValue, version => version.ToModel(), ct);

    public Task<AssetResponseDto> GetAssetInfoAsync(Guid id, CancellationToken ct = default) =>
        GetObjectAsync(_client.Assets[id].ToGetRequestInformation(),
            Client.Models.AssetResponseDto.CreateFromDiscriminatorValue, asset => asset.ToModel(), ct);

    public Task<IReadOnlyList<AssetFaceResponseDto>> GetFacesAsync(Guid assetId, CancellationToken ct = default) =>
        GetListAsync(_client.Faces.ToGetRequestInformation(c => c.QueryParameters.Id = assetId),
            Client.Models.AssetFaceResponseDto.CreateFromDiscriminatorValue, face => face.ToModel(), ct);

    public Task<IReadOnlyList<AlbumResponseDto>> GetAlbumsForAssetAsync(Guid assetId, CancellationToken ct = default) =>
        GetListAsync(_client.Albums.ToGetRequestInformation(c => c.QueryParameters.AssetId = assetId),
            Client.Models.AlbumResponseDto.CreateFromDiscriminatorValue, album => album.ToModel(), ct);

    public Task<IReadOnlyList<AlbumResponseDto>> GetAllAlbumsAsync(CancellationToken ct = default) =>
        GetListAsync(_client.Albums.ToGetRequestInformation(),
            Client.Models.AlbumResponseDto.CreateFromDiscriminatorValue, album => album.ToModel(), ct);

    public Task<ImmichPeoplePage> GetPeopleAsync(long page, int size, CancellationToken ct = default) =>
        GetObjectAsync(_client.People.ToGetRequestInformation(c =>
            {
                c.QueryParameters.Page = page;
                c.QueryParameters.Size = size;
                c.QueryParameters.WithHidden = false;
            }),
            PeopleResponseDto.CreateFromDiscriminatorValue, people => people.ToModel(), ct);

    public Task<ImmichFileResponse> GetPersonThumbnailAsync(Guid id, CancellationToken ct = default) =>
        GetFileAsync(_client.People[id].Thumbnail.ToGetRequestInformation(), ct);

    public Task<IReadOnlyList<TagResponseDto>> GetAllTagsAsync(CancellationToken ct = default) =>
        GetListAsync(_client.Tags.ToGetRequestInformation(),
            Client.Models.TagResponseDto.CreateFromDiscriminatorValue, tag => tag.ToModel(), ct);

    public Task<IReadOnlyList<AssetResponseDto>> SearchRandomAsync(RandomSearchDto request, CancellationToken ct = default) =>
        GetListAsync(_client.Search.Random.ToPostRequestInformation(request),
            Client.Models.AssetResponseDto.CreateFromDiscriminatorValue, asset => asset.ToModel(), ct);

    public Task<long> CountAssetsAsync(StatisticsSearchDto request, CancellationToken ct = default) =>
        GetObjectAsync(_client.Search.Statistics.ToPostRequestInformation(request),
            SearchStatisticsResponseDto.CreateFromDiscriminatorValue,
            statistics => ImmichMapping.Require(statistics.Total, "total number of assets"), ct);

    public Task<ImmichAssetIdsPage> SearchAssetIdsAsync(MetadataSearchDto request, CancellationToken ct = default) =>
        GetObjectAsync(_client.Search.Metadata.ToPostRequestInformation(request),
            SearchResponseDto.CreateFromDiscriminatorValue, page => page.ToModel(), ct);

    public Task<IReadOnlyList<ImmichMemory>> SearchMemoriesAsync(DateOnly day, MemoryType type, CancellationToken ct = default)
    {
        var request = _client.Memories.ToGetRequestInformation(c => c.QueryParameters.Type = type);

        // Not by the generated parameter: Kiota writes its dates in the current culture's calendar, and
        // a server set to Thai would ask for the memories of the year 2568.
        request.QueryParameters["for"] = day.ToString("O");

        return GetListAsync(request, MemoryResponseDto.CreateFromDiscriminatorValue, memory => memory.ToModel(), ct);
    }

    public Task<ImmichFileResponse> GetAssetPreviewAsync(Guid id, CancellationToken ct = default) =>
        GetFileAsync(_client.Assets[id].Thumbnail.ToGetRequestInformation(c =>
        {
            // The version with Immich's crop or rotation applied. Immich falls back to the original
            // when an asset has no edits.
            c.QueryParameters.Edited = true;
            c.QueryParameters.Size = AssetMediaSize.Preview;
        }), ct);

    public Task<ImmichFileResponse> PlayAssetVideoAsync(Guid id, string? rangeHeader = null, CancellationToken ct = default) =>
        GetFileAsync(_client.Assets[id].Video.Playback.ToGetRequestInformation(c =>
        {
            if (!string.IsNullOrEmpty(rangeHeader))
            {
                c.Headers.Add("Range", rangeHeader);
            }
        }), ct);

    private Task<TModel> GetObjectAsync<TDto, TModel>(RequestInformation request, ParsableFactory<TDto> factory,
        Func<TDto, TModel> toModel, CancellationToken ct) where TDto : IParsable =>
        GetJsonAsync(request, JsonValueKind.Object, json => toModel(json.GetObjectValue(factory)), ct);

    private Task<IReadOnlyList<TModel>> GetListAsync<TDto, TModel>(RequestInformation request, ParsableFactory<TDto> factory,
        Func<TDto, TModel> toModel, CancellationToken ct) where TDto : IParsable =>
        GetJsonAsync<IReadOnlyList<TModel>>(request, JsonValueKind.Array,
            json => json.GetCollectionOfObjectValues(factory).Select(toModel).ToList(), ct);

    private async Task<T> GetJsonAsync<T>(RequestInformation request, JsonValueKind expected,
        Func<JsonParseNode, T> read, CancellationToken ct)
    {
        using var response = await SendAsync(request, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);

        try
        {
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);

            // Kiota reads any other kind of document as an object with nothing in it, or an empty list,
            // so an answer that is not Immich's would pass for an account without a photo.
            if (json.RootElement.ValueKind != expected)
            {
                throw new JsonException($"The response is not a JSON {expected}, but {json.RootElement.ValueKind}.");
            }

            return read(new JsonParseNode(json.RootElement));
        }
        // An InvalidOperationException is how Kiota fails on a number where it expects an enum's name.
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            var operation = Describe(request);
            throw new ImmichApiException(operation, (int)response.StatusCode, null,
                $"Immich's response to {operation} could not be read.", e);
        }
    }

    private async Task<ImmichFileResponse> GetFileAsync(RequestInformation request, CancellationToken ct)
    {
        var response = await SendAsync(request, ct);

        // Disposed here only when there is nothing to hand back that would do it. Left undisposed, a
        // response whose body cannot be read holds its connection until the garbage collector comes
        // for it.
        try
        {
            return new ImmichFileResponse(
                (int)response.StatusCode,
                await response.Content.ReadAsStreamAsync(ct),
                ContentHeader(response, "Content-Type"),
                ContentHeader(response, "Content-Range"),
                response.Content.Headers.ContentLength,
                owner: response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends the request and returns the response to it, if that is the success it should be, for the
    /// caller to dispose. Returned as soon as its headers are in, so that a video plays while the rest
    /// of it is still on its way.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(RequestInformation request, CancellationToken ct)
    {
        using var message = (await _requestBuilder.ConvertToNativeRequestAsync<HttpRequestMessage>(request, ct))!;
        message.RequestUri = new Uri(BaseUrl + request.URI.PathAndQuery, UriKind.RelativeOrAbsolute);

        var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);

        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent)
        {
            return response;
        }

        using (response)
        {
            throw new ImmichApiException(Describe(request), (int)response.StatusCode,
                await response.Content.ReadAsStringAsync(ct));
        }
    }

    // As the header was sent, which its parsed form is not when it cannot be parsed.
    private static string? ContentHeader(HttpResponseMessage response, string name) =>
        response.Content.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    // Without the query, which the operation does not need to be told by.
    private static string Describe(RequestInformation request) => $"{request.HttpMethod} {request.URI.AbsolutePath}";
}
