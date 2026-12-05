using System.Net;
using System.Text.Json.Nodes;
using Lowfin.Companion.Discord;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SkiaSharp;
using Xunit;
namespace Lowfin.Companion.Tests;
public sealed class DiscordArtworkTests : IDisposable {
    private readonly string folder=Path.Combine(Path.GetTempPath(),"lowfin-original-artwork-"+Guid.NewGuid().ToString("N"));
    public void Dispose(){if(Directory.Exists(folder))Directory.Delete(folder,true);}
    private sealed class Handler : HttpMessageHandler {
        public int Uploads,Registrations,SourceReads;public byte[]? Uploaded,Source;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation) {
            if(request.RequestUri!.Host=="covers.example.invalid") {
                SourceReads++;Assert.False(request.Headers.Contains("Authorization"));return new(HttpStatusCode.OK){Content=new ByteArrayContent(Source!)};
            }
            if(request.RequestUri!.Host is "uguu.se" or "catbox.moe" or "litterbox.catbox.moe" or "basepic.com" or "img402.dev") {
                Uploads++;Assert.False(request.Headers.Contains("Authorization"));
                var content=Assert.IsType<MultipartFormDataContent>(request.Content);var file=Assert.Single(content,x=>x.Headers.ContentDisposition!.FileName is not null);Assert.Equal("image/png",file.Headers.ContentType!.MediaType);Uploaded=await file.ReadAsByteArrayAsync(cancellation);
                string body=request.RequestUri.Host switch {
                    "uguu.se"=>"{\"success\":true,\"files\":[{\"url\":\"https://n.uguu.se/cover.png\"}]}",
                    "basepic.com"=>"{\"image_url\":\"https://basepic.com/example/cover.png\"}",
                    "img402.dev"=>"{\"url\":\"https://i.img402.dev/cover.png\"}",
                    "catbox.moe"=>"https://files.catbox.moe/cover.png",
                    _=>"https://litter.catbox.moe/cover.png"
                };
                return new(HttpStatusCode.OK){Content=new StringContent(body)};
            }
            Assert.Equal("discord.com",request.RequestUri.Host);Assert.Equal("fake-discord-token",Assert.Single(request.Headers.GetValues("Authorization")));Registrations++;
            var registration=JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellation))!;var registeredUrl=registration["urls"]![0]!.GetValue<string>();var url=new Uri(registeredUrl);Assert.Equal(url.Host is "basepic.com" or "i.img402.dev"?"":"?lowfin_artwork_rev=2",url.Query);
            return new(HttpStatusCode.OK){Content=new StringContent("[{\"external_asset_path\":\"external/original-cover\"}]")};
        }
    }
    [Theory][InlineData(true,false)][InlineData(false,false)][InlineData(false,true)]
    public async Task OriginalPipelineRendersCorrectMimeUsesSeasonOrSeriesAndPersistsUploads(bool seasonHasCover,bool remoteSource) {
        Directory.CreateDirectory(folder);string imagePath=Path.Combine(folder,"poster.png");
        using(var bitmap=new SKBitmap(64,96)){using var canvas=new SKCanvas(bitmap);canvas.Clear(SKColors.Red);using var image=SKImage.FromBitmap(bitmap);using var png=image.Encode(SKEncodedImageFormat.Png,90);File.WriteAllBytes(imagePath,png.ToArray());}
        byte[] sourceBytes=File.ReadAllBytes(imagePath);
        var info=new ItemImageInfo {Path=remoteSource?"https://covers.example.invalid/poster.png":imagePath,Type=ImageType.Primary,DateModified=DateTime.UtcNow};
        var series=new Series {Id=Guid.NewGuid(),Name="Series",ImageInfos=[info]};var season=new Season {Id=Guid.NewGuid(),Name="Season",SeriesId=series.Id,ImageInfos=seasonHasCover?[info]:[]};
        var first=new Episode {Id=Guid.NewGuid(),Name="Episode 1",SeasonId=season.Id,SeriesId=series.Id};var next=new Episode {Id=Guid.NewGuid(),Name="Episode 2",SeasonId=season.Id,SeriesId=series.Id};
        var items=new Dictionary<Guid,BaseItem>{{series.Id,series},{season.Id,season},{first.Id,first},{next.Id,next}};
        var library=new Mock<ILibraryManager>();library.Setup(x=>x.GetItemById(It.IsAny<Guid>())).Returns<Guid>(id=>items.GetValueOrDefault(id));
        var paths=new Mock<IApplicationPaths>();paths.SetupGet(x=>x.CachePath).Returns(folder);
        var handler=new Handler {Source=sourceBytes};var clients=new Mock<IHttpClientFactory>();clients.Setup(x=>x.CreateClient(It.IsAny<string>())).Returns(()=>new HttpClient(handler,false));
        var cache=new ArtworkUploadCache(paths.Object,NullLogger<ArtworkUploadCache>.Instance);var artwork=new DiscordArtwork(library.Object,clients.Object,cache);
        var options=new DiscordOptions {ApplicationId="123",UploadArtwork=true};
        Assert.Equal("mp:external/original-cover",await artwork.Resolve(first,options,"fake-discord-token",default));
        Assert.Equal("mp:external/original-cover",await artwork.Resolve(next,options,"fake-discord-token",default));Assert.Equal(1,handler.Uploads);Assert.Equal(1,handler.Registrations);Assert.Equal(remoteSource?1:0,handler.SourceReads);
        var diagnostics=artwork.Diagnostics();Assert.Single(diagnostics);Assert.Equal("https://n.uguu.se/cover.png?lowfin_artwork_rev=2",diagnostics[0].SourceUrl);Assert.Equal("mp:external/original-cover",diagnostics[0].AssetPath);Assert.DoesNotContain("fake-discord-token",System.Text.Json.JsonSerializer.Serialize(diagnostics));
        using var decoded=SKBitmap.Decode(handler.Uploaded!);Assert.Equal(512,decoded.Width);Assert.Equal(512,decoded.Height);
        var stored=JsonNode.Parse(File.ReadAllText(cache.FilePath))!.AsObject();string source=(seasonHasCover?season.Id:series.Id).ToString("N");Assert.Contains(stored.Select(x=>x.Key),key=>key.StartsWith(source+"|"));
        var reopened=new DiscordArtwork(library.Object,clients.Object,new ArtworkUploadCache(paths.Object,NullLogger<ArtworkUploadCache>.Instance));
        Assert.Equal("mp:external/original-cover",await reopened.Resolve(first,options,"fake-discord-token",default));Assert.Equal(1,handler.Uploads);Assert.Equal(2,handler.Registrations);
        options.ArtworkUploadProvider=RpcArtworkHost.Catbox;
        Assert.NotNull(await reopened.Resolve(next,options,"fake-discord-token",default));Assert.Equal(2,handler.Uploads);
        Assert.NotNull(await reopened.Resolve(first,options,"fake-discord-token",default));Assert.Equal(2,handler.Uploads);
        options.ArtworkUploadProvider=RpcArtworkHost.Uguu;
        Assert.NotNull(await reopened.Resolve(next,options,"fake-discord-token",default));Assert.Equal(2,handler.Uploads);
        options.ArtworkUploadProvider=RpcArtworkHost.Litterbox;options.ArtworkUploadHours=1;
        Assert.NotNull(await reopened.Resolve(next,options,"fake-discord-token",default));Assert.Equal(3,handler.Uploads);
        options.ArtworkUploadHours=24;
        Assert.NotNull(await reopened.Resolve(first,options,"fake-discord-token",default));Assert.Equal(4,handler.Uploads);
        foreach(var provider in new[]{RpcArtworkHost.BasePic,RpcArtworkHost.Img402}) {
            int before=handler.Uploads;options.ArtworkUploadProvider=provider;
            Assert.NotNull(await reopened.Resolve(first,options,"fake-discord-token",default));Assert.Equal(before+1,handler.Uploads);
            Assert.NotNull(await reopened.Resolve(next,options,"fake-discord-token",default));Assert.Equal(before+1,handler.Uploads);
            options.ArtworkUploadHours=1;Assert.NotNull(await reopened.Resolve(next,options,"fake-discord-token",default));Assert.Equal(before+1,handler.Uploads);
        }
    }
}
