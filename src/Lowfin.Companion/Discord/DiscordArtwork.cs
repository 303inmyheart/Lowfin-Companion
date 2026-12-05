using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
namespace Lowfin.Companion.Discord;
/// <summary>Companion configuration adapter around the original Discord artwork pipeline.</summary>
public sealed class DiscordArtwork {
    private readonly ILibraryManager library;
    private readonly CoverService covers;
    private readonly DiscordAssetService assets;
    private readonly ArtworkUploadCache? uploads;
    private readonly ILogger<DiscordArtwork> log;
    private readonly DiscordTokenProtection? protection;
    public DiscordArtwork(ILibraryManager library,IHttpClientFactory clients,ArtworkUploadCache? uploads=null,ILoggerFactory? logs=null,DiscordTokenProtection? protection=null) {
        this.protection=protection;this.library=library;this.uploads=uploads;logs??=NullLoggerFactory.Instance;
        covers=new(library,clients,logs.CreateLogger<CoverService>());
        assets=new(clients,logs.CreateLogger<DiscordAssetService>());
        log=logs.CreateLogger<DiscordArtwork>();
    }
    public DiscordAssetService.ArtworkAssetDiagnostic[] Diagnostics()=>assets.Diagnostics();
    public async Task<DiscordAssetService.ArtworkAssetDiagnostic?[]> ProbeVariants(string source,Guid user,DiscordOptions options,CancellationToken cancellation) {
        if(!DiscordAssetService.CanProbe(source))throw new ArgumentException("Expected a public built-in-host image URL without query parameters.");
        if(!options.Enabled||string.IsNullOrWhiteSpace(options.ApplicationId))throw new InvalidOperationException("Discord RPC is disabled.");
        var mapping=options.User(user)??throw new UnauthorizedAccessException();
        if(protection is null&&DiscordTokenProtection.IsProtected(mapping.DiscordToken))throw new InvalidOperationException("Token protection is unavailable.");
        string token=protection?.Read(mapping.JellyfinUserId,mapping.DiscordToken)??mapping.DiscordToken;
        var original=await assets.ProbeRegistration(source,options.ApplicationId,token,cancellation).ConfigureAwait(false);
        string revisedUrl=ArtworkUploads.DiscordUrl(source);
        if(revisedUrl==source)return [original];
        var revised=await assets.ProbeRegistration(revisedUrl,options.ApplicationId,token,cancellation).ConfigureAwait(false);
        return [original,revised];
    }
    public sealed record Resolution(string? Asset,bool Retry);
    public async Task<string?> Resolve(BaseItem item,DiscordOptions options,string token,CancellationToken cancellation)=>(await ResolveWithStatus(item,options,token,cancellation).ConfigureAwait(false)).Asset;
    public async Task<Resolution> ResolveWithStatus(BaseItem item,DiscordOptions options,string token,CancellationToken cancellation) {
        string? url=null;
        if(options.UploadArtwork)url=await UploadLocal(item,options,cancellation).ConfigureAwait(false);
        url??=string.IsNullOrWhiteSpace(options.FallbackImageUrl)?null:options.FallbackImageUrl;
        var asset=await ResolvePublic(url,options.ApplicationId,token,cancellation).ConfigureAwait(false);
        if(options.UploadArtwork||url is not null)log.LogInformation("Discord RPC artwork for item {ItemId}: public URL available: {HasUrl}, outgoing artwork available: {Available}, delivery {Delivery}, artwork cache revision {Revision}.",item.Id,url is not null,asset is not null,asset?.StartsWith("https://",StringComparison.Ordinal)==true?"direct-url":"registered-proxy",ArtworkUploads.DiscordCacheRevision);
        return new(asset,assets.NeedsPreparationRetry(url is null?null:ArtworkUploads.DiscordUrl(url),options.ApplicationId));
    }
    public Task<string?> ResolvePublic(string? url,string applicationId,string token,CancellationToken cancellation) {
        if(string.IsNullOrWhiteSpace(url))return Task.FromResult<string?>(null);
        if(!url.StartsWith("mp:",StringComparison.Ordinal)&&(!Uri.TryCreate(url,UriKind.Absolute,out var parsed)||parsed.Scheme!="https"||!string.IsNullOrEmpty(parsed.UserInfo)))return Task.FromResult<string?>(null);
        return assets.ResolveAsync(ArtworkUploads.DiscordUrl(url),applicationId,token,cancellation);
    }
    // Same order as ActivityBuilder.ImageItemCandidates in the supplied source.
    private static IEnumerable<Guid> Candidates(BaseItem item) {
        if(item is Episode episode) {
            if(episode.SeasonId!=Guid.Empty)yield return episode.SeasonId;
            if(episode.SeriesId!=Guid.Empty)yield return episode.SeriesId;
            yield return episode.Id;
        }else if(item is Audio audio) {
            yield return audio.Id;if(audio.AlbumEntity is not null)yield return audio.AlbumEntity.Id;
        }else {
            yield return item.Id;if(item.ParentId!=Guid.Empty)yield return item.ParentId;
        }
    }
    private BaseItem ImageItem(BaseItem item) {
        foreach(var id in Candidates(item)) {
            var candidate=id==item.Id?item:library.GetItemById(id);
            if(candidate?.HasImage(ImageType.Primary,0)==true) {
                log.LogInformation("Discord RPC artwork source for item {ItemId}: {SourceType} {SourceId}.",item.Id,candidate.GetType().Name,candidate.Id);return candidate;
            }
        }
        log.LogWarning("Discord RPC artwork: no primary image found for item {ItemId} or its artwork parents.",item.Id);return item;
    }
    private async Task<string?> UploadLocal(BaseItem item,DiscordOptions options,CancellationToken cancellation) {
        try {
            string profile=ArtworkUploads.Profile(options.ArtworkUploadProvider,options.ArtworkUploadHours);
            var source=ImageItem(item);var info=source.GetImageInfo(ImageType.Primary,0);
            string key=string.Format(CultureInfo.InvariantCulture,"{0}|{1}|{2}",source.Id.ToString("N",CultureInfo.InvariantCulture),info?.DateModified.Ticks??0,profile);
            if(uploads?.Get(key) is {} cached)return cached;
            var image=await covers.RenderAsync(source.Id,cancellation).ConfigureAwait(false);
            if(image is null) {
                image=await covers.ReadSourceAsync(source.Id,cancellation).ConfigureAwait(false);
                if(image is null)return null;
                log.LogWarning("Discord RPC artwork: uploading the original image for item {ItemId} because square rendering failed.",item.Id);
            }
            var uploaded=await assets.UploadAsync(image,cancellation,options.ArtworkUploadProvider,options.ArtworkUploadHours).ConfigureAwait(false);
            if(uploaded is not null)uploads?.Set(key,uploaded,ArtworkUploads.CacheLifetime(options.ArtworkUploadProvider,options.ArtworkUploadHours));
            return uploaded;
        }catch(OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}
        catch(Exception error){log.LogWarning("Discord RPC artwork upload failed for item {ItemId} ({Kind}).",item.Id,error.GetType().Name);return null;}
    }
}
