using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace OKP.Core.Interface.Acgrip;

internal sealed record NamedItem(long Id, string Name);
internal sealed record ApiUser(string DisplayName, NamedItem[] Teams);
internal sealed record PublishTarget(long CategoryId, long? TeamId);
internal sealed record PostRequest(string Title, string Content, ReadOnlyMemory<byte> Torrent,
    long CategoryId, long? TeamId, string ContentFormat = "bbcode");
internal sealed record PublishedPost(long Id, string? Url);
internal sealed record ApiError(string Code, long? ExistingId);
internal sealed record ApiResponse<T>(T? Data, ApiError? Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiResponse<ApiUser>), TypeInfoPropertyName = "UserResponse")]
[JsonSerializable(typeof(ApiResponse<NamedItem[]>), TypeInfoPropertyName = "CategoryResponse")]
[JsonSerializable(typeof(ApiResponse<PublishedPost>), TypeInfoPropertyName = "PostResponse")]
[JsonSerializable(typeof(PostRequest))]
internal partial class AcgripJson : JsonSerializerContext;

internal sealed class AcgripApi
{
    private readonly HttpClient client;

    public AcgripApi(HttpClient client, string token)
    {
        this.client = client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public Task<ApiUser> GetUserAsync() => SendAsync("me", AcgripJson.Default.UserResponse);
    public Task<NamedItem[]> GetCategoriesAsync() => SendAsync("categories", AcgripJson.Default.CategoryResponse);

    public async Task<PublishTarget> PrepareAsync(string? name, string category)
    {
        var user = await GetUserAsync();
        if (user.Teams is null || string.IsNullOrWhiteSpace(user.DisplayName))
            throw new HttpRequestException("Invalid /me response");

        var teams = user.Teams.Where(team => team.Name == name).ToArray();
        if (teams.Length > 1 || teams.Any(team => team.Id <= 0))
            throw new HttpRequestException($"Cannot resolve a unique team ID for '{name}'", null, HttpStatusCode.Forbidden);
        if (string.IsNullOrWhiteSpace(name) || (teams.Length == 0 && user.DisplayName != name))
        {
            var availableTeams = string.Join(", ", user.Teams.Select(team => team.Name));
            throw new HttpRequestException($"Unknown publishing identity '{name}'. Display name: '{user.DisplayName}', teams: [{availableTeams}]",
                null, HttpStatusCode.Forbidden);
        }

        var categories = await GetCategoriesAsync();
        if (!long.TryParse(category, out var id) || !categories.Any(item => item.Id == id))
            throw new HttpRequestException($"Unknown category_id: {category}", null, HttpStatusCode.BadRequest);
        return new(id, teams.FirstOrDefault()?.Id);
    }

    public async Task<PublishedPost> PublishAsync(PublishTarget target, string title, string content, ReadOnlyMemory<byte> torrent)
    {
        const int maxBodySize = 17 * 1024 * 1024;
        var request = new PostRequest(title, content, torrent, target.CategoryId, target.TeamId);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, AcgripJson.Default.PostRequest);
        if (bytes.Length > maxBodySize)
            throw new HttpRequestException("JSON body exceeds 17 MiB", null, HttpStatusCode.RequestEntityTooLarge);

        using var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var post = await SendAsync("posts", AcgripJson.Default.PostResponse, body);
        if (post.Id <= 0) throw new HttpRequestException("Missing data.id in /posts response");
        return post;
    }

    private async Task<T> SendAsync<T>(string path, JsonTypeInfo<ApiResponse<T>> type, HttpContent? body = null) where T : class
    {
        // A lost response does not mean the post was not created. Never replay a publish automatically.
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path) { Content = body };
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new HttpRequestException($"Timeout waiting for /{path}", ex, HttpStatusCode.RequestTimeout);
        }
        using var responseScope = response;
        ApiResponse<T>? result;
        try
        {
            result = JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(), type);
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException($"Invalid JSON from /{path}", ex, response.StatusCode);
        }

        if (result?.Error is { } error)
        {
            var existing = error.ExistingId is long id ? $", existing_id: {id}" : "";
            throw new HttpRequestException($"/{path}: {error.Code}{existing}", null, response.StatusCode);
        }
        var expected = body is null ? HttpStatusCode.OK : HttpStatusCode.Created;
        if (response.StatusCode != expected || result?.Data is null)
            throw new HttpRequestException($"Unexpected response from /{path}", null, response.StatusCode);
        return result.Data;
    }
}
