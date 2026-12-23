using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel.Framework;
using FModel.Api.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Serilog;

namespace FModel.Api;

/// <summary>
/// api.fortniteapi.com endpoints used to diff a local asset against the same asset in a previously shipped build.
/// </summary>
public class FortniteApiComEndpoint : AbstractApiProvider
{
    private const string _BASE_URL = "https://api.fortniteapi.com/v1";

    /// <summary>Exports can be several MB big, the default 5s request timeout is not enough for them.</summary>
    private static readonly TimeSpan _ExportTimeout = TimeSpan.FromSeconds(120);

    private ApiComVersion[] _versions;

    public FortniteApiComEndpoint(RestClient client) : base(client) { }

    public async Task<(ApiComVersion[] Versions, string Error)> GetVersionsAsync(CancellationToken token)
    {
        var request = new FRestRequest($"{_BASE_URL}/versions")
        {
            Interceptors = [_interceptor]
        };
        var response = await _client.ExecuteAsync<ApiComVersion[]>(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);
        return response.IsSuccessful && response.Data is { Length: > 0 }
            ? (response.Data, null)
            : (null, response.IsSuccessful ? "no versions" : DescribeFailure(response));
    }

    /// <summary>
    /// Version the current build is compared against: the one tagged <c>previous</c>, or the second most recent one.
    /// Error says why there is none.
    /// </summary>
    public async Task<(ApiComVersion Version, string Error)> GetPreviousVersionAsync(CancellationToken token)
    {
        if (_versions is null)
        {
            (_versions, var error) = await GetVersionsAsync(token).ConfigureAwait(false);
            if (_versions is null)
                return (null, error);
        }

        // 一つ前のビルドは読み込みが止まっている (HIBERNATING) ことが多いが、書き出しはできる。
        // 状態で絞ると previous が外れて最新 (latest) を「一つ前」として返してしまうので、状態は見ない
        var known = _versions.Where(v => !string.IsNullOrEmpty(v.Id)).ToArray();
        var previous = known.FirstOrDefault(v => v.IsPrevious) ??
                       known.FirstOrDefault(v => !v.IsLatest && v.IsReady) ??
                       known.FirstOrDefault(v => !v.IsLatest);
        return (previous, previous is null ? "no previous version" : null);
    }

    private static string DescribeFailure(RestResponse response)
        => response.StatusCode == 0 ? response.ErrorMessage ?? "no response" : $"{(int) response.StatusCode} {response.StatusDescription}";

    /// <summary>
    /// Exports <paramref name="path"/> as it was in <paramref name="version"/> and returns its json the same way
    /// the local provider serializes a package, so both sides of a diff line up.
    /// </summary>
    public async Task<ApiComExportResult> GetExportAsync(string path, string version, CancellationToken token)
    {
        var request = new FRestRequest($"{_BASE_URL}/export")
        {
            Interceptors = [_interceptor],
            Timeout = _ExportTimeout
        };
        request.AddQueryParameter("Path", path);
        request.AddQueryParameter("Version", version);

        var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);

        if (string.IsNullOrWhiteSpace(response.Content))
            return new ApiComExportResult { StatusCode = (int) response.StatusCode, Error = DescribeFailure(response) };

        try
        {
            var root = JObject.Parse(response.Content);
            if (!response.IsSuccessful)
                return new ApiComExportResult { StatusCode = (int) response.StatusCode, Error = root.Value<string>("error_description") ?? root.Value<string>("error") ?? response.StatusDescription };

            if (root["jsonOutput"] is not { } output)
                return new ApiComExportResult { StatusCode = (int) response.StatusCode, Error = "The API response did not contain any export." };

            return new ApiComExportResult { StatusCode = (int) response.StatusCode, Json = output.ToString(Formatting.Indented) };
        }
        catch (JsonException e)
        {
            return new ApiComExportResult { StatusCode = (int) response.StatusCode, Error = e.Message };
        }
    }
}
