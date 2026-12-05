using System.Net;
using Lowfin.Companion.Discord;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
namespace Lowfin.Companion.Tests;
public sealed class ArtworkUploadsTests {
    private static readonly byte[] Png=[0x89,0x50,0x4e,0x47,13,10,26,10];
    [Theory]
    [InlineData(RpcArtworkHost.Uguu,"https://uguu.se/upload",1)]
    [InlineData(RpcArtworkHost.Catbox,"https://catbox.moe/user/api.php",2)]
    [InlineData(RpcArtworkHost.Litterbox,"https://litterbox.catbox.moe/resources/internals/api.php",3)]
    [InlineData(RpcArtworkHost.BasePic,"https://basepic.com/api/v1/images",2)]
    [InlineData(RpcArtworkHost.Img402,"https://img402.dev/api/free",1)]
    public async Task KeylessMultipartMatchesHost(RpcArtworkHost host,string endpoint,int fields) {
        using var request=ArtworkUploads.Request(host,24,Png);
        Assert.Equal(endpoint,request.RequestUri!.AbsoluteUri);Assert.Equal(HttpMethod.Post,request.Method);Assert.False(request.Headers.Contains("Authorization"));Assert.Equal("Lowfin-Companion",Assert.Single(request.Headers.UserAgent).Product!.Name);
        var parts=Assert.IsType<MultipartFormDataContent>(request.Content).ToArray();Assert.Equal(fields,parts.Length);
        var file=parts.Single(x=>x.Headers.ContentDisposition!.FileName is not null);
        Assert.Equal(host switch {RpcArtworkHost.Uguu=>"files[]",RpcArtworkHost.BasePic or RpcArtworkHost.Img402=>"image",_=>"fileToUpload"},file.Headers.ContentDisposition!.Name!.Trim('"'));
        Assert.Equal("cover.png",file.Headers.ContentDisposition.FileName!.Trim('"'));Assert.Equal("image/png",file.Headers.ContentType!.MediaType);Assert.Equal(Png,await file.ReadAsByteArrayAsync());
        if(host is RpcArtworkHost.Catbox or RpcArtworkHost.Litterbox)Assert.Equal("fileupload",await parts.Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="reqtype").ReadAsStringAsync());
        if(host==RpcArtworkHost.Litterbox)Assert.Equal("24h",await parts.Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="time").ReadAsStringAsync());
        if(host==RpcArtworkHost.BasePic)Assert.Equal("7",await parts.Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="expires_in_days").ReadAsStringAsync());
    }
    [Theory][InlineData(1)][InlineData(12)][InlineData(24)][InlineData(72)]
    public async Task LitterboxExpiryIsSupportedAndCacheExpiresEarlier(int hours) {
        using var request=ArtworkUploads.Request(RpcArtworkHost.Litterbox,hours,Png);
        Assert.Equal(hours+"h",await ((MultipartFormDataContent)request.Content!).Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="time").ReadAsStringAsync());
        Assert.True(ArtworkUploads.CacheLifetime(RpcArtworkHost.Litterbox,hours)<TimeSpan.FromHours(hours));
    }
    [Fact]public void CacheProfilesAndValidation() {
        Assert.Equal(TimeSpan.FromMinutes(150),ArtworkUploads.CacheLifetime(RpcArtworkHost.Uguu,24));Assert.Equal(TimeSpan.FromDays(7),ArtworkUploads.CacheLifetime(RpcArtworkHost.Catbox,24));
        Assert.NotEqual(ArtworkUploads.Profile(RpcArtworkHost.Uguu,24),ArtworkUploads.Profile(RpcArtworkHost.Catbox,24));
        Assert.NotEqual(ArtworkUploads.Profile(RpcArtworkHost.Litterbox,1),ArtworkUploads.Profile(RpcArtworkHost.Litterbox,24));
        Assert.Throws<ArgumentException>(()=>ArtworkUploads.Request((RpcArtworkHost)99,24,Png));Assert.Throws<ArgumentException>(()=>ArtworkUploads.Request(RpcArtworkHost.Litterbox,2,Png));Assert.Throws<ArgumentException>(()=>ArtworkUploads.Request(RpcArtworkHost.Uguu,24,[]));
    }
    [Theory][InlineData("https://files.example.invalid/cover.png",true)][InlineData("https://files.example.invalid/cover.png\n",true)][InlineData("http://files.example.invalid/cover.png",false)][InlineData("https://user:password@files.example.invalid/cover.png",false)][InlineData("<html>error</html>",false)][InlineData("https://files.example.invalid/two words",false)]
    public void PlainResponsesRequirePublicHttpsUrl(string response,bool accepted) {
        Assert.Equal(accepted,ArtworkUploads.Url(RpcArtworkHost.Catbox,response) is not null);Assert.Equal(accepted,ArtworkUploads.Url(RpcArtworkHost.Litterbox,response) is not null);
    }
    [Theory]
    [InlineData("{\"success\":true,\"files\":[{\"url\":\"https://files.example.invalid/cover.png\"}]}",true)]
    [InlineData("{\"success\":false,\"files\":[{\"url\":\"https://files.example.invalid/cover.png\"}]}",false)]
    [InlineData("{\"success\":true,\"files\":[]}",false)]
    [InlineData("{\"success\":true,\"files\":[{\"url\":\"http://files.example.invalid/cover.png\"}]}",false)]
    public void UguuJsonRequiresSuccessAndValidUrl(string body,bool accepted)=>Assert.Equal(accepted,ArtworkUploads.Url(RpcArtworkHost.Uguu,body) is not null);
    [Theory]
    [InlineData(RpcArtworkHost.BasePic,"{\"image_url\":\"https://basepic.com/example/cover.png\",\"page_url\":\"https://basepic.com/example\",\"delete_key\":\"fake-delete-secret\"}","https://basepic.com/example/cover.png")]
    [InlineData(RpcArtworkHost.Img402,"{\"url\":\"https://i.img402.dev/cover.png\",\"expiresAt\":null,\"img402\":{\"news\":\"ignored\"}}","https://i.img402.dev/cover.png")]
    [InlineData(RpcArtworkHost.BasePic,"{\"page_url\":\"https://basepic.com/example\"}",null)]
    [InlineData(RpcArtworkHost.Img402,"{\"error\":\"daily_limit\"}",null)]
    [InlineData(RpcArtworkHost.BasePic,"{\"image_url\":\"https://private.example.invalid/cover.png\"}",null)]
    [InlineData(RpcArtworkHost.Img402,"{\"url\":\"https://i.img402.dev.evil.example.invalid/cover.png\"}",null)]
    [InlineData(RpcArtworkHost.BasePic,"{\"image_url\":\"https://basepic.com/example/cover.png?signature=secret\"}",null)]
    [InlineData(RpcArtworkHost.Img402,"{\"url\":\"http://i.img402.dev/cover.png\"}",null)]
    public void NewHostsExtractOnlyDirectPublicImageUrls(RpcArtworkHost host,string body,string? expected)=>Assert.Equal(expected,ArtworkUploads.Url(host,body));
    [Theory][InlineData(RpcArtworkHost.BasePic,3,6)][InlineData(RpcArtworkHost.Img402,4,7)]
    public void NewHostsHaveDistinctPersistentProfilesAndSafeReuseLifetimes(RpcArtworkHost host,int numeric,int days) {
        Assert.Equal(numeric,(int)host);Assert.Equal(0,(int)RpcArtworkHost.Uguu);Assert.Equal(1,(int)RpcArtworkHost.Catbox);Assert.Equal(2,(int)RpcArtworkHost.Litterbox);
        Assert.Equal(TimeSpan.FromDays(days),ArtworkUploads.CacheLifetime(host,24));Assert.Equal(ArtworkUploads.Profile(host,1),ArtworkUploads.Profile(host,24));
        Assert.NotEqual(ArtworkUploads.Profile(RpcArtworkHost.Catbox,24),ArtworkUploads.Profile(host,24));
        var serializer=new System.Xml.Serialization.XmlSerializer(typeof(DiscordOptions));using var writer=new StringWriter();serializer.Serialize(writer,new DiscordOptions{ArtworkUploadProvider=host});
        Assert.Equal(host,((DiscordOptions)serializer.Deserialize(new StringReader(writer.ToString()))!).ArtworkUploadProvider);
    }
    [Fact]public void OriginalJpegFallbackKeepsCorrectContentType() {
        using var request=ArtworkUploads.Request(RpcArtworkHost.Catbox,24,[0xff,0xd8,0xff]);
        var file=Assert.Single((MultipartFormDataContent)request.Content!,x=>x.Headers.ContentDisposition!.FileName is not null);
        Assert.Equal("image/jpeg",file.Headers.ContentType!.MediaType);Assert.Equal("cover.jpg",file.Headers.ContentDisposition!.FileName!.Trim('"'));
    }
    [Theory]
    [InlineData("https://files.catbox.moe/cover.png")]
    [InlineData("https://litter.catbox.moe/cover.png")]
    [InlineData("https://n.uguu.se/cover.png")]
    public void DiscordProxyRevisionIsStableAndDoesNotChangeUploadLocation(string url) {
        var revised=ArtworkUploads.DiscordUrl(url);Assert.Equal(new Uri(url).GetLeftPart(UriPartial.Path),new Uri(revised).GetLeftPart(UriPartial.Path));
        Assert.Equal("?lowfin_artwork_rev=2",new Uri(revised).Query);Assert.Equal(revised,ArtworkUploads.DiscordUrl(revised));
    }
    [Fact]public void DiscordRevisionPreservesOtherQueryParametersAndReplacesOldRevision() {
        var revised=ArtworkUploads.DiscordUrl("https://files.catbox.moe/cover.png?size=512&lowfin_artwork_rev=1");
        Assert.Equal("?size=512&lowfin_artwork_rev=2",new Uri(revised).Query);
    }
    [Theory][InlineData("https://custom.example.invalid/cover.png?signature=keep")][InlineData("mp:external/original-cover")][InlineData("https://files.catbox.moe.evil.example.invalid/cover.png")]
    public void CustomAndDiscordAssetUrlsStayUnchanged(string url)=>Assert.Equal(url,ArtworkUploads.DiscordUrl(url));
    private sealed class Handler : HttpMessageHandler {
        public int Calls;public bool Cancel;public bool Oversize;public bool DnsFailure;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
            Calls++;if(DnsFailure)throw new HttpRequestException(HttpRequestError.NameResolutionError,"Simulated DNS failure");if(Cancel)throw new OperationCanceledException(ct);
            return Task.FromResult(new HttpResponseMessage(request.RequestUri!.Host=="uguu.se"?HttpStatusCode.ServiceUnavailable:HttpStatusCode.OK){Content=new StringContent(Oversize?new string('x',65537):"https://files.example.invalid/cover.png")});
        }
    }
    private static DiscordAssetService Service(Handler handler,TimeProvider? clock=null) {
        var factory=new Mock<IHttpClientFactory>();factory.Setup(x=>x.CreateClient(MediaBrowser.Common.Net.NamedClient.Default)).Returns(()=>new HttpClient(handler,false));return new(factory.Object,NullLogger<DiscordAssetService>.Instance,clock);
    }
    [Fact]public async Task FailedProviderDoesNotBlockAnotherOrSilentlySwitch() {
        var handler=new Handler();var service=Service(handler);
        Assert.Null(await service.UploadAsync(Png,default));Assert.Null(await service.UploadAsync(Png,default));Assert.Equal(1,handler.Calls);
        Assert.NotNull(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));Assert.Equal(2,handler.Calls);
    }
    [Fact]public async Task UploadUsesJellyfinConfiguredNetworkClient() {
        var handler=new Handler();var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(x=>x.CreateClient(MediaBrowser.Common.Net.NamedClient.Default)).Returns(()=>new HttpClient(handler,false));
        var service=new DiscordAssetService(factory.Object,NullLogger<DiscordAssetService>.Instance);
        Assert.NotNull(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));
        factory.Verify(x=>x.CreateClient(MediaBrowser.Common.Net.NamedClient.Default),Times.Once);
    }
    private sealed class Clock : TimeProvider {
        public DateTimeOffset Now=new(2030,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    [Fact]public async Task TransientDnsFailureRetriesAfterOneMinute() {
        var clock=new Clock();var handler=new Handler {DnsFailure=true};var service=Service(handler,clock);
        Assert.Null(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));handler.DnsFailure=false;
        clock.Now=clock.Now.AddSeconds(59);Assert.Null(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));Assert.Equal(1,handler.Calls);
        clock.Now=clock.Now.AddSeconds(2);Assert.NotNull(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));Assert.Equal(2,handler.Calls);
    }
    [Fact]public async Task HttpRefusalKeepsFullBackoff() {
        var clock=new Clock();var handler=new Handler();var service=Service(handler,clock);
        Assert.Null(await service.UploadAsync(Png,default));clock.Now=clock.Now.AddMinutes(2);
        Assert.Null(await service.UploadAsync(Png,default));Assert.Equal(1,handler.Calls);
        clock.Now=clock.Now.AddMinutes(14);Assert.Null(await service.UploadAsync(Png,default));Assert.Equal(2,handler.Calls);
    }
    [Fact]public async Task CallerCancellationDoesNotBlockProvider() {
        var handler=new Handler {Cancel=true};var service=Service(handler);using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.UploadAsync(Png,cancelled.Token,RpcArtworkHost.Catbox));
        handler.Cancel=false;Assert.NotNull(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));
    }
    [Fact]public async Task OversizeResponseIsRejectedAndBackedOff() {
        var handler=new Handler {Oversize=true};var service=Service(handler);Assert.Null(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));handler.Oversize=false;Assert.Null(await service.UploadAsync(Png,default,RpcArtworkHost.Catbox));Assert.Equal(1,handler.Calls);
    }
}
