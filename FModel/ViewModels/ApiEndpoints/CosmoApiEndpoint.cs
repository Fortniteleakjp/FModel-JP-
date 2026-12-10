using System.Collections.Concurrent;
using System.Net;
using System.Threading.Tasks;
using FModel.Framework;
using RestSharp;
using Serilog;

namespace FModel.ViewModels.ApiEndpoints;

/// <summary>
/// Epic's cosmo image service (the [EpicCosmoService] section of DefaultGame.ini).
/// Item shop images are not shipped with the game since 42.30 and are only served from there.
/// </summary>
public class CosmoApiEndpoint : AbstractApiProvider
{
    // url -> png, null when the service has nothing for it, so the same url is not requested again
    private readonly ConcurrentDictionary<string, byte[]> _images = new();

    public CosmoApiEndpoint(RestClient client) : base(client) { }

    public async Task<byte[]> GetImageAsync(string url)
    {
        if (_images.TryGetValue(url, out var cached))
            return cached;

        var request = new FRestRequest(url);
        var response = await _client.ExecuteAsync(request).ConfigureAwait(false);
        var data = response.StatusCode == HttpStatusCode.OK && response.RawBytes is { Length: > 0 } bytes ? bytes : null;
        if (data == null && response.StatusCode != HttpStatusCode.NotFound)
        {
            // timeouts and server errors are not cached, they may succeed next time
            Log.Warning("Cosmo: {Url} returned {Status} {Error}", url, response.StatusCode, response.ErrorMessage);
            return null;
        }

        _images[url] = data;
        return data;
    }

    public byte[] GetImage(string url)
    {
        return GetImageAsync(url).GetAwaiter().GetResult();
    }
}
