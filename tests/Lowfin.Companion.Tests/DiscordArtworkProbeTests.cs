using System.Net;
using System.Text.Json.Nodes;
using Lowfin.Companion.Discord;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;
namespace Lowfin.Companion.Tests;
public sealed class DiscordArtworkProbeTests {
    private const string Source="https://files.catbox.moe/cover.png";
    private sealed class Handler : HttpMessageHandler {
        public int Registrations,Images;public readonly List<string> Sources=[];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellation) {
            if(request.RequestUri!.Host=="discord.com") {
                Registrations++;Assert.Equal("fake-secret",Assert.Single(request.Headers.GetValues("Authorization")));
                var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellation))!;var url=body["urls"]![0]!.GetValue<string>();Sources.Add(url);
                var source=new Uri(url);string query=source.Query;string path="external/probe-test/"+(query.Length>0?Uri.EscapeDataString(query)+"/":"")+source.GetLeftPart(UriPartial.Path).Replace("https://","https/",StringComparison.Ordinal);
                return new(HttpStatusCode.OK){Content=new StringContent("[{\"external_asset_path\":\""+path+"\"}]")};
            }
            Assert.Equal("media.discordapp.net",request.RequestUri.Host);Assert.False(request.Headers.Contains("Authorization"));Assert.False(request.Headers.Contains("Cookie"));Images++;
            return request.RequestUri.AbsolutePath.Contains("%3F",StringComparison.OrdinalIgnoreCase)?new(HttpStatusCode.BadGateway):new(HttpStatusCode.OK){Content=new ByteArrayContent([137,80,78,71,13,10,26,10])};
        }
    }
    [Theory][InlineData("https://basepic.com/example/cover.png")][InlineData("https://i.img402.dev/cover.png")]
    public async Task NewHostsAreProbedOnceWithoutCreatingAnotherQueryVariant(string source) {
        var user=Guid.NewGuid();var options=new DiscordOptions {Enabled=true,ApplicationId="123",Users=[new(){JellyfinUserId=user.ToString(),DiscordToken="fake-secret"}]};
        var handler=new Handler();var factory=new Mock<IHttpClientFactory>();factory.Setup(x=>x.CreateClient(NamedClient.Default)).Returns(()=>new HttpClient(handler,false));
        var artwork=new DiscordArtwork(new Mock<ILibraryManager>().Object,factory.Object);var result=Assert.Single(await artwork.ProbeVariants(source,user,options,default));
        Assert.Equal(source,result!.SourceUrl);Assert.True(result.Prepared);Assert.Equal("registered-proxy",result.Delivery);Assert.Equal(1,handler.Registrations);Assert.Equal(1,handler.Images);
    }
    [Fact]public async Task AdministratorComparisonKeepsOriginalAndRevisedUrlsSeparateWithoutReadingMediaOrUploading() {
        var user=Guid.NewGuid();var options=new DiscordOptions {Enabled=true,ApplicationId="123",Users=[new(){JellyfinUserId=user.ToString(),DiscordToken="fake-secret"}]};
        var handler=new Handler();var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);factory.Setup(x=>x.CreateClient(NamedClient.Default)).Returns(()=>new HttpClient(handler,false));
        var library=new Mock<ILibraryManager>(MockBehavior.Strict);var artwork=new DiscordArtwork(library.Object,factory.Object);
        var results=await artwork.ProbeVariants(Source,user,options,default);
        Assert.Equal(2,handler.Registrations);Assert.Equal(Source,handler.Sources[0]);Assert.Equal(Source+"?lowfin_artwork_rev=2",handler.Sources[1]);
        Assert.Equal(true,results[0]!.Prepared);Assert.Equal(200,results[0]!.ProxyStatus);Assert.Equal(false,results[1]!.Prepared);Assert.Equal(502,results[1]!.ProxyStatus);
        Assert.DoesNotContain("fake-secret",System.Text.Json.JsonSerializer.Serialize(results));library.VerifyNoOtherCalls();
    }
    [Theory][InlineData("https://private.example.invalid/cover.png")][InlineData("https://files.catbox.moe/cover.png?signature=secret")][InlineData("http://files.catbox.moe/cover.png")]
    public async Task PrivateOrSignedSourcesAreRejectedWithoutNetworkAccess(string source) {
        var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);var artwork=new DiscordArtwork(new Mock<ILibraryManager>().Object,factory.Object);
        await Assert.ThrowsAsync<ArgumentException>(()=>artwork.ProbeVariants(source,Guid.NewGuid(),new(),default));factory.VerifyNoOtherCalls();
    }
    [Fact]public async Task DisabledIntegrationAndMissingMappingAreRejectedBeforeAnyExternalRequest() {
        var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);var artwork=new DiscordArtwork(new Mock<ILibraryManager>().Object,factory.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>artwork.ProbeVariants(Source,Guid.NewGuid(),new(),default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>artwork.ProbeVariants(Source,Guid.NewGuid(),new(){Enabled=true,ApplicationId="123"},default));factory.VerifyNoOtherCalls();
    }
}
