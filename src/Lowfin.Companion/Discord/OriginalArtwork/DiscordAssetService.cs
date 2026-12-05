// Adapted from Discord artwork components supplied privately for this project.
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Lowfin.Companion.Discord;

/// <summary>
/// Turns an ordinary image URL into something Discord accepts as an activity asset.
/// Discord only renders assets uploaded to the application, or external URLs that were
/// registered through the external-assets endpoint, which hands back an "mp:external/..."
/// path. Results are cached because the endpoint is rate limited.
/// </summary>
public sealed class DiscordAssetService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    // How long to leave the upload host alone after it refuses one.
    private static readonly TimeSpan UploadCooldown = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DiscordAssetService> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    // Set when the upload host pushes back, so a refusal is not answered with more requests.
    private readonly ConcurrentDictionary<RpcArtworkHost,DateTime> _uploadBlockedUntil=new();

    public DiscordAssetService(IHttpClientFactory httpClientFactory, ILogger<DiscordAssetService> logger,TimeProvider? clock=null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _clock = clock??TimeProvider.System;
    }

    /// <summary>
    /// Registers <paramref name="imageUrl"/> with Discord and returns the mp: path, or null
    /// when the image could not be registered.
    /// </summary>
    public async Task<string?> ResolveAsync(
        string? imageUrl,
        string applicationId,
        string token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(imageUrl) || string.IsNullOrWhiteSpace(applicationId))
        {
            return null;
        }

        if (imageUrl.StartsWith("mp:", StringComparison.Ordinal))
        {
            return imageUrl;
        }

        var key = applicationId + "|" + imageUrl;
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > _clock.GetUtcNow().UtcDateTime)
        {
            return DeliveryAsset(imageUrl,cached);
        }

        try
        {
            var client = _httpClientFactory.CreateClient(NamedClient.Default);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://discord.com/api/v9/applications/{applicationId}/external-assets");

            request.Headers.TryAddWithoutValidation("Authorization", token);
            request.Headers.TryAddWithoutValidation("User-Agent", DiscordGateway.UserAgent);
            request.Content = JsonContent.Create(new ExternalAssetRequest { Urls = new[] { imageUrl } });

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Discord rejected the artwork {Url}: HTTP {Status}",
                    SafeUrl(imageUrl),
                    (int)response.StatusCode);
                return null;
            }

            var assets = await response.Content
                .ReadFromJsonAsync<ExternalAsset[]>(cancellationToken)
                .ConfigureAwait(false);

            var path = assets is { Length: > 0 } ? assets[0].ExternalAssetPath : null;
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var prepared=await PreparePublicArtwork(client,imageUrl,path,cancellationToken).ConfigureAwait(false);
            var resolved = "mp:" + path;
            var entry=new CacheEntry(resolved,_clock.GetUtcNow().UtcDateTime.Add(prepared?.Ready==false?TimeSpan.FromMinutes(2):CacheLifetime),prepared);
            _cache[key] = entry;
            string outgoing=DeliveryAsset(imageUrl,entry);
            if(outgoing!=resolved)_logger.LogInformation("Discord RPC artwork delivery: using the original public image URL after proxy preparation failed (HTTP {Status}).",prepared?.HttpStatus);
            return outgoing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to register artwork {Url} with Discord", SafeUrl(imageUrl));
            return null;
        }
    }

    /// <summary>Upload to one selected keyless host; failures never silently switch providers.</summary>
    public async Task<string?> UploadAsync(byte[] data,CancellationToken cancellationToken,RpcArtworkHost host=RpcArtworkHost.Uguu,int hours=24) {
        if(_uploadBlockedUntil.TryGetValue(host,out var until)&&_clock.GetUtcNow().UtcDateTime<until)return null;
        try {
            using var request=ArtworkUploads.Request(host,hours,data);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);timeout.CancelAfter(TimeSpan.FromSeconds(20));
            // Keep Jellyfin's configured DNS/IPv4/IPv6 connection handling, as before host selection existed.
            using var client=_httpClientFactory.CreateClient(NamedClient.Default);
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
            if(!response.IsSuccessStatusCode){_uploadBlockedUntil[host]=_clock.GetUtcNow().UtcDateTime.Add(UploadCooldown);_logger.LogWarning("Discord artwork host {Host} refused upload (HTTP {Status}); pausing this host for 15 minutes.",host,(int)response.StatusCode);return null;}
            using var input=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var body=new MemoryStream();byte[] buffer=new byte[4096];int read;
            while((read=await input.ReadAsync(buffer,timeout.Token).ConfigureAwait(false))>0){if(body.Length+read>65536)throw new IOException("Oversized artwork upload response.");body.Write(buffer,0,read);}
            string? url=ArtworkUploads.Url(host,System.Text.Encoding.UTF8.GetString(body.ToArray()));
            if(url is null){_uploadBlockedUntil[host]=_clock.GetUtcNow().UtcDateTime.Add(UploadCooldown);_logger.LogWarning("Discord artwork host {Host} returned no valid image URL; pausing this host for 15 minutes.",host);}
            return url;
        }catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){throw;}
        catch(Exception error){
            var cooldown=error is HttpRequestException or HttpIOException or OperationCanceledException?TimeSpan.FromMinutes(1):UploadCooldown;
            _uploadBlockedUntil[host]=_clock.GetUtcNow().UtcDateTime.Add(cooldown);
            string kind=error is HttpRequestException http?http.HttpRequestError.ToString():error.GetType().Name;
            string cause=error.InnerException switch {HttpIOException io=>io.HttpRequestError.ToString(),System.Net.Sockets.SocketException socket=>socket.SocketErrorCode.ToString(),{} inner=>inner.GetType().Name,_=>"none"};
            _logger.LogWarning("Discord artwork upload to {Host} failed ({Kind}, cause {Cause}); pausing this host for {Minutes} minutes.",host,kind,cause,cooldown.TotalMinutes);return null;
        }
    }

    private static string SafeUrl(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var url)?url.GetLeftPart(UriPartial.Authority):"(configured image)";

    public static bool CanProbe(string url)=>url is {Length:>0 and <=2048}&&PublicUpload(url)&&!url.Contains('?');
    public async Task<ArtworkAssetDiagnostic?> ProbeRegistration(string source,string applicationId,string token,CancellationToken cancellation) {
        _cache.TryRemove(applicationId+"|"+source,out _);
        await ResolveAsync(source,applicationId,token,cancellation).ConfigureAwait(false);
        return _cache.TryGetValue(applicationId+"|"+source,out var value)?Diagnostic(source,value):null;
    }
    private static bool PublicUpload(string url)=>ArtworkUploads.IsPublicUpload(url);
    private async Task<Preparation?> PreparePublicArtwork(HttpClient client,string sourceUrl,string path,CancellationToken cancellation) {
        if(!PublicUpload(sourceUrl))return null;
        string relative=path.StartsWith("mp:",StringComparison.Ordinal)?path[3..]:path;
        var source=new Uri(sourceUrl);string origin=source.GetLeftPart(UriPartial.Path).Replace("https://","https/",StringComparison.Ordinal);
        string suffix="/"+origin;if(!relative.EndsWith(suffix,StringComparison.Ordinal))return null;
        string assetPrefix=relative[..^suffix.Length];
        // Discord may place the escaped source query between the proxy hash and /https/.
        if(source.Query.Length>0) {
            string querySegment="/"+Uri.EscapeDataString(source.Query);
            if(assetPrefix.EndsWith(querySegment,StringComparison.OrdinalIgnoreCase))assetPrefix=assetPrefix[..^querySegment.Length];
        }
        if(!System.Text.RegularExpressions.Regex.IsMatch(assetPrefix,@"^external/[A-Za-z0-9_-]+$"))return null;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);budget.CancelAfter(TimeSpan.FromSeconds(4));
        long started=System.Diagnostics.Stopwatch.GetTimestamp();int? status=null;
        try {
            for(int attempt=0;attempt<3;attempt++) {
                using var request=new HttpRequestMessage(HttpMethod.Get,"https://media.discordapp.net/"+relative);
                request.Headers.UserAgent.ParseAdd("Lowfin-Companion/"+typeof(DiscordAssetService).Assembly.GetName().Version!.ToString(3));
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,budget.Token).ConfigureAwait(false);status=(int)response.StatusCode;
                if(response.IsSuccessStatusCode&&response.Content.Headers.ContentLength is not >8*1024*1024) {
                    using var body=await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                    byte[] buffer=new byte[16384],prefix=new byte[8];int count=0,total=0,read;
                    while((read=await body.ReadAsync(buffer,budget.Token).ConfigureAwait(false))>0) {
                        total+=read;if(total>8*1024*1024)break;
                        int copy=Math.Min(read,prefix.Length-count);if(copy>0){Buffer.BlockCopy(buffer,0,prefix,count,copy);count+=copy;}
                    }
                    bool image=(count>=8&&prefix.AsSpan().SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))||(count>=3&&prefix[0]==255&&prefix[1]==216&&prefix[2]==255);
                    if(total<=8*1024*1024&&image)return Prepared(true,status,started);
                }
                if(status==429)break;
                if(attempt<2)await Task.Delay(150*(attempt+1),budget.Token).ConfigureAwait(false);
            }
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}
        catch(Exception error){_logger.LogDebug("Discord artwork preparation unavailable ({Kind}).",error.GetType().Name);}
        return Prepared(false,status,started);
    }
    private Preparation Prepared(bool ready,int? status,long started) {
        var result=new Preparation(ready,status,(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        _logger.LogInformation("Discord RPC artwork preparation: ready {Ready}, proxy HTTP {Status}, elapsed {ElapsedMs} ms.",ready,status,result.ElapsedMs);return result;
    }
    public bool NeedsPreparationRetry(string? imageUrl,string applicationId)=>imageUrl is not null&&_cache.TryGetValue(applicationId+"|"+imageUrl,out var cached)&&cached.Prepared?.Ready==false;
    // Gateway documentation accepts an external HTTPS URL when sending an activity;
    // mp: paths are received asset identifiers. Let Discord resolve the original public
    // link when a pre-registered proxy is unavailable. This is the same uploaded file,
    // without our proxy-cache query marker, and never a private/signed fallback URL.
    // Do not turn a refusal or rate limit into another delivery attempt.
    private static string DeliveryAsset(string source,CacheEntry entry)=>
        entry.Prepared is {Ready:false,HttpStatus:null or >=500 or >=200 and <300}&&PublicUpload(source)
            ?new Uri(source).GetLeftPart(UriPartial.Path):entry.Value;
    private static ArtworkAssetDiagnostic Diagnostic(string source,CacheEntry entry)=>new(
        source,entry.Value,entry.ExpiresAt,entry.Prepared?.Ready,entry.Prepared?.HttpStatus,entry.Prepared?.ElapsedMs,
        DeliveryAsset(source,entry)==entry.Value?"registered-proxy":"direct-url");
    /// <summary>Public upload links only; signed/private fallback URLs and credentials are omitted.</summary>
    public ArtworkAssetDiagnostic[] Diagnostics()=>_cache.ToArray().Select(pair=> {
        int separator=pair.Key.IndexOf('|');string url=separator<0?"":pair.Key[(separator+1)..];
        return PublicUpload(url)?Diagnostic(url,pair.Value):null;
    }).OfType<ArtworkAssetDiagnostic>().OrderByDescending(x=>x.ExpiresAt).Take(32).ToArray();
    public sealed record ArtworkAssetDiagnostic(string SourceUrl,string AssetPath,DateTime ExpiresAt,bool? Prepared,int? ProxyStatus,long? PreparationMs,string Delivery);
    private sealed record Preparation(bool Ready,int? HttpStatus,long ElapsedMs);
    private readonly record struct CacheEntry(string Value, DateTime ExpiresAt,Preparation? Prepared=null);

    private sealed class ExternalAssetRequest
    {
        [JsonPropertyName("urls")]
        public string[] Urls { get; set; } = Array.Empty<string>();
    }

    private sealed class ExternalAsset
    {
        [JsonPropertyName("external_asset_path")]
        public string? ExternalAssetPath { get; set; }
    }
}
