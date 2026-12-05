using System.Net;
using System.Net.Http.Headers;
using Lowfin.Companion.Discord;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
namespace Lowfin.Companion.Tests;
public sealed class ArtworkPreparationTests {
    private const string Source="https://files.catbox.moe/cover.png?lowfin_artwork_rev=2";
    private const string Path="external/proxy-test/https/files.catbox.moe/cover.png";
    private static readonly byte[] Png=[137,80,78,71,13,10,26,10];
    private sealed class Clock : TimeProvider {
        public DateTimeOffset Now=new(2030,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class Handler : HttpMessageHandler {
        public int Registrations,Probes;public HttpStatusCode ProxyStatus=HttpStatusCode.OK;public byte[] Body=Png;
        public bool WaitForCancellation,Oversize;public string AssetPath=Path;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation) {
            if(request.RequestUri!.Host=="discord.com") {
                Registrations++;Assert.Equal("fake-secret",Assert.Single(request.Headers.GetValues("Authorization")));
                return new(HttpStatusCode.OK){Content=new StringContent("[{\"external_asset_path\":\""+AssetPath+"\"}]")};
            }
            Assert.Equal("media.discordapp.net",request.RequestUri.Host);Assert.Equal(HttpMethod.Get,request.Method);
            Assert.Equal("/"+AssetPath,request.RequestUri.AbsolutePath);Assert.Empty(request.RequestUri.Query);Assert.False(request.Headers.Contains("Authorization"));Assert.False(request.Headers.Contains("Cookie"));Probes++;
            if(WaitForCancellation)await Task.Delay(Timeout.Infinite,cancellation);
            var content=new ByteArrayContent(Body);content.Headers.ContentType=new MediaTypeHeaderValue("image/png");if(Oversize)content.Headers.ContentLength=9*1024*1024;
            return new(ProxyStatus){Content=content};
        }
    }
    private static DiscordAssetService Service(Handler handler,TimeProvider? clock=null) {
        var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);factory.Setup(x=>x.CreateClient(NamedClient.Default)).Returns(()=>new HttpClient(handler,false));
        return new(factory.Object,NullLogger<DiscordAssetService>.Instance,clock);
    }
    [Theory][InlineData(false)][InlineData(true)]public async Task NewPublicCoverIsFetchedBeforeResolutionCompletesAndCached(bool encodedQuery) {
        string path=encodedQuery?"external/proxy-test/%3Flowfin_artwork_rev%3D2/https/files.catbox.moe/cover.png":Path;
        var handler=new Handler {AssetPath=path};var service=Service(handler);
        Assert.Equal("mp:"+path,await service.ResolveAsync(Source,"123","fake-secret",default));Assert.Equal(1,handler.Registrations);Assert.Equal(1,handler.Probes);
        Assert.False(service.NeedsPreparationRetry(Source,"123"));var diagnostic=Assert.Single(service.Diagnostics());Assert.Equal(true,diagnostic.Prepared);Assert.Equal(200,diagnostic.ProxyStatus);
        Assert.Equal("mp:"+path,await service.ResolveAsync(Source,"123","fake-secret",default));Assert.Equal(1,handler.Registrations);Assert.Equal(1,handler.Probes);
    }
    [Theory]
    [InlineData("external/proxy-test/%3Flowfin_artwork_rev%3D1/https/files.catbox.moe/cover.png")]
    [InlineData("external/proxy-test/extra/https/files.catbox.moe/cover.png")]
    public async Task UnexpectedProxySegmentsAreNotFetched(string path) {
        var handler=new Handler {AssetPath=path};var service=Service(handler);
        Assert.NotNull(await service.ResolveAsync(Source,"123","fake-secret",default));Assert.Equal(0,handler.Probes);
    }
    [Fact]public async Task UnavailableProxyRetainsRegisteredAssetAndRecoversAfterShortCacheExpiry() {
        var clock=new Clock();var handler=new Handler {ProxyStatus=HttpStatusCode.NotFound};var service=Service(handler,clock);
        Assert.Equal("mp:"+Path,await service.ResolveAsync(Source,"123","fake-secret",default));Assert.True(service.NeedsPreparationRetry(Source,"123"));Assert.Equal(3,handler.Probes);
        var diagnostic=Assert.Single(service.Diagnostics());Assert.Equal(false,diagnostic.Prepared);Assert.Equal(404,diagnostic.ProxyStatus);
        handler.ProxyStatus=HttpStatusCode.OK;clock.Now=clock.Now.AddMinutes(3);
        Assert.Equal("mp:"+Path,await service.ResolveAsync(Source,"123","fake-secret",default));Assert.False(service.NeedsPreparationRetry(Source,"123"));Assert.Equal(2,handler.Registrations);Assert.Equal(4,handler.Probes);
    }
    [Theory][InlineData(502)][InlineData(503)][InlineData(200)]
    public async Task BrokenProxyUsesOriginalPublicUrlUntilRecoveryWithoutAnotherUpload(int status) {
        var clock=new Clock();var handler=new Handler {ProxyStatus=(HttpStatusCode)status,Body="not an image"u8.ToArray()};var service=Service(handler,clock);
        const string original="https://files.catbox.moe/cover.png";
        Assert.Equal(original,await service.ResolveAsync(Source,"123","fake-secret",default));
        Assert.Equal(original,await service.ResolveAsync(Source,"123","fake-secret",default));
        Assert.Equal(1,handler.Registrations);Assert.Equal(3,handler.Probes);Assert.True(service.NeedsPreparationRetry(Source,"123"));
        var diagnostic=Assert.Single(service.Diagnostics());Assert.Equal("direct-url",diagnostic.Delivery);Assert.Equal("mp:"+Path,diagnostic.AssetPath);
        handler.ProxyStatus=HttpStatusCode.OK;handler.Body=Png;clock.Now=clock.Now.AddMinutes(3);
        Assert.Equal("mp:"+Path,await service.ResolveAsync(Source,"123","fake-secret",default));
        Assert.Equal(2,handler.Registrations);Assert.Equal(4,handler.Probes);Assert.Equal("registered-proxy",Assert.Single(service.Diagnostics()).Delivery);
    }
    [Theory][InlineData(403)][InlineData(404)][InlineData(429)]
    public async Task ProxyRefusalAndRateLimitDoNotTriggerDirectDelivery(int status) {
        var handler=new Handler {ProxyStatus=(HttpStatusCode)status};var service=Service(handler);
        Assert.Equal("mp:"+Path,await service.ResolveAsync(Source,"123","fake-secret",default));
        Assert.Equal("registered-proxy",Assert.Single(service.Diagnostics()).Delivery);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task HtmlAndOversizedResponsesAreNotMarkedReady(bool oversized) {
        var handler=new Handler {Body=oversized?Png:"<html>not an image</html>"u8.ToArray(),Oversize=oversized};var service=Service(handler);
        Assert.NotNull(await service.ResolveAsync(Source,"123","fake-secret",default));Assert.True(service.NeedsPreparationRetry(Source,"123"));Assert.Equal(false,Assert.Single(service.Diagnostics()).Prepared);
    }
    [Fact]public async Task RateLimitDoesNotCauseRepeatedWarmupRequests() {
        var handler=new Handler {ProxyStatus=HttpStatusCode.TooManyRequests};var service=Service(handler);
        Assert.NotNull(await service.ResolveAsync(Source,"123","fake-secret",default));Assert.Equal(1,handler.Probes);Assert.True(service.NeedsPreparationRetry(Source,"123"));
    }
    [Fact]public async Task CallerCancellationIsPreserved() {
        var handler=new Handler {WaitForCancellation=true};var service=Service(handler);using var cancellation=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ResolveAsync(Source,"123","fake-secret",cancellation.Token));Assert.Empty(service.Diagnostics());
    }
    [Fact]public async Task SlowProxyCannotHoldPresenceIndefinitely() {
        var handler=new Handler {WaitForCancellation=true};var service=Service(handler);var timer=System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("https://files.catbox.moe/cover.png",await service.ResolveAsync(Source,"123","fake-secret",default));
        Assert.True(timer.Elapsed<TimeSpan.FromSeconds(8));Assert.True(service.NeedsPreparationRetry(Source,"123"));Assert.Equal(false,Assert.Single(service.Diagnostics()).Prepared);
        Assert.Equal("direct-url",Assert.Single(service.Diagnostics()).Delivery);
    }
    [Fact]public async Task UnknownAssetFormatsAndPrivateFallbacksAreNotProbed() {
        var handler=new Handler {AssetPath="external/legacy-format"};var service=Service(handler);
        Assert.NotNull(await service.ResolveAsync(Source,"123","fake-secret",default));Assert.Equal(0,handler.Probes);Assert.False(service.NeedsPreparationRetry(Source,"123"));
        Assert.NotNull(await service.ResolveAsync("https://private.example.invalid/cover.png?signature=secret","123","fake-secret",default));Assert.Equal(0,handler.Probes);
        Assert.Single(service.Diagnostics());Assert.DoesNotContain("signature",System.Text.Json.JsonSerializer.Serialize(service.Diagnostics()));
    }
}
