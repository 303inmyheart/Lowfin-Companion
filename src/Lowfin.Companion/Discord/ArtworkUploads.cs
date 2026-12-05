using System.Net.Http.Headers;
using System.Text.Json;

namespace Lowfin.Companion.Discord;

public enum RpcArtworkHost { Uguu=0,Catbox=1,Litterbox=2,BasePic=3,Img402=4 }

/// <summary>Fixed, keyless image hosts; no Jellyfin URL, credentials or media names leave the server.</summary>
public static class ArtworkUploads {
    public const string DiscordCacheRevision="2";
    /// <summary>Refresh stale Discord proxy entries without uploading unchanged covers again.</summary>
    public static string DiscordUrl(string url) {
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!string.IsNullOrEmpty(uri.UserInfo))return url;
        if(!uri.Host.Equals("files.catbox.moe",StringComparison.OrdinalIgnoreCase)&&!uri.Host.Equals("litter.catbox.moe",StringComparison.OrdinalIgnoreCase)&&!uri.Host.EndsWith(".uguu.se",StringComparison.OrdinalIgnoreCase))return url;
        const string parameter="lowfin_artwork_rev=";
        var parts=uri.Query.TrimStart('?').Split('&',StringSplitOptions.RemoveEmptyEntries).Where(x=>!x.StartsWith(parameter,StringComparison.OrdinalIgnoreCase));
        return new UriBuilder(uri){Query=string.Join("&",parts.Append(parameter+DiscordCacheRevision))}.Uri.AbsoluteUri;
    }
    public static string Profile(RpcArtworkHost host,int hours) {
        if(!Enum.IsDefined(host)||host==RpcArtworkHost.Litterbox&&hours is not (1 or 12 or 24 or 72))throw new ArgumentException("Invalid artwork host settings.");
        return host+":"+(host==RpcArtworkHost.Litterbox?hours:0);
    }
    public static TimeSpan CacheLifetime(RpcArtworkHost host,int hours) {
        Profile(host,hours);
        return host switch {
            RpcArtworkHost.Catbox or RpcArtworkHost.Img402=>TimeSpan.FromDays(7),
            RpcArtworkHost.BasePic=>TimeSpan.FromDays(6), // Uploads explicitly request seven-day retention.
            RpcArtworkHost.Litterbox=>TimeSpan.FromMinutes(Math.Min(150,hours*60-10)),
            _=>TimeSpan.FromMinutes(150)
        };
    }
    public static HttpRequestMessage Request(RpcArtworkHost host,int hours,byte[] data) {
        Profile(host,hours);if(data.Length==0||data.Length>8*1024*1024)throw new ArgumentException("Invalid artwork size.");
        string endpoint=host switch {
            RpcArtworkHost.Uguu=>"https://uguu.se/upload",
            RpcArtworkHost.Catbox=>"https://catbox.moe/user/api.php",
            RpcArtworkHost.Litterbox=>"https://litterbox.catbox.moe/resources/internals/api.php",
            RpcArtworkHost.BasePic=>"https://basepic.com/api/v1/images",
            RpcArtworkHost.Img402=>"https://img402.dev/api/free",
            _=>throw new ArgumentException("Invalid artwork host.")
        };
        bool png=data.Length>=8&&data[0]==0x89&&data[1]==0x50&&data[2]==0x4e&&data[3]==0x47;
        var content=new MultipartFormDataContent();
        if(host is RpcArtworkHost.Catbox or RpcArtworkHost.Litterbox)content.Add(new StringContent("fileupload"),"reqtype");
        if(host==RpcArtworkHost.Litterbox)content.Add(new StringContent(hours+"h"),"time");
        if(host==RpcArtworkHost.BasePic)content.Add(new StringContent("7"),"expires_in_days");
        var file=new ByteArrayContent(data);file.Headers.ContentType=new MediaTypeHeaderValue(png?"image/png":"image/jpeg");
        string field=host switch {RpcArtworkHost.Uguu=>"files[]",RpcArtworkHost.BasePic or RpcArtworkHost.Img402=>"image",_=>"fileToUpload"};
        content.Add(file,field,png?"cover.png":"cover.jpg");
        var request=new HttpRequestMessage(HttpMethod.Post,endpoint){Content=content};
        // These public upload endpoints reject or close requests with an empty User-Agent.
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Lowfin-Companion",typeof(ArtworkUploads).Assembly.GetName().Version!.ToString(3)));
        return request;
    }
    public static string? Url(RpcArtworkHost host,string body) {
        string? value=body.Trim();
        if(host==RpcArtworkHost.Uguu) {
            using var json=JsonDocument.Parse(body);var root=json.RootElement;
            if(!root.TryGetProperty("success",out var success)||success.ValueKind!=JsonValueKind.True||!root.TryGetProperty("files",out var files)||files.ValueKind!=JsonValueKind.Array||files.GetArrayLength()==0||!files[0].TryGetProperty("url",out var url)||url.ValueKind!=JsonValueKind.String)return null;
            value=url.GetString();
        } else if(host is RpcArtworkHost.BasePic or RpcArtworkHost.Img402) {
            using var json=JsonDocument.Parse(body);
            if(!json.RootElement.TryGetProperty(host==RpcArtworkHost.BasePic?"image_url":"url",out var url)||url.ValueKind!=JsonValueKind.String)return null;
            value=url.GetString();
        }
        if(value is null||value.Length>2048||value.Any(char.IsWhiteSpace)||!Uri.TryCreate(value,UriKind.Absolute,out var parsed)||parsed.Scheme!="https"||string.IsNullOrEmpty(parsed.Host)||!string.IsNullOrEmpty(parsed.UserInfo))return null;
        if(host is RpcArtworkHost.BasePic or RpcArtworkHost.Img402&&(!IsPublicUpload(value)||parsed.Host!=(host==RpcArtworkHost.BasePic?"basepic.com":"i.img402.dev")))return null;
        return value;
    }
    /// <summary>Only fixed-host, unsigned image URLs are eligible for public diagnostics and proxy checks.</summary>
    public static bool IsPublicUpload(string url)=>System.Text.RegularExpressions.Regex.IsMatch(url,
        @"^https://(?:(?:files\.catbox\.moe|litter\.catbox\.moe|[A-Za-z0-9-]+\.uguu\.se|i\.img402\.dev)/[A-Za-z0-9._-]+|basepic\.com/[A-Za-z0-9_-]+/[A-Za-z0-9._-]+)\.(?:png|jpe?g)(?:\?lowfin_artwork_rev=[A-Za-z0-9._-]+)?$");
}
