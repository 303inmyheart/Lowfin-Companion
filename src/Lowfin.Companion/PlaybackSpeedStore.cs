using System.Collections.Concurrent;
using System.Text.Json;

namespace Lowfin.Companion;

public sealed record PlaybackSpeedState(bool Configured,int SpeedPercent,long Revision,DateTimeOffset? UpdatedAt);
public sealed record PlaybackSpeedUpdateRequest(int SpeedPercent);

/// <summary>Persists one validated global playback speed per authenticated Jellyfin user.</summary>
public sealed class PlaybackSpeedStore(string directory) {
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid,object> gates=new();
    private string PathFor(Guid user)=>Path.Combine(directory,user.ToString("N"),"playback-speed.json");
    public PlaybackSpeedState Get(Guid user) {
        if(user==Guid.Empty)throw new ArgumentException("Invalid user.");
        lock(gates.GetOrAdd(user,_=>new object()))return Read(user);
    }
    public PlaybackSpeedState Set(Guid user,int speedPercent) {
        if(user==Guid.Empty)throw new ArgumentException("Invalid user.");
        Validate(speedPercent);
        lock(gates.GetOrAdd(user,_=>new object())) {
            var previous=Read(user);var next=new PlaybackSpeedState(true,speedPercent,previous.Revision+1,DateTimeOffset.UtcNow);
            string path=PathFor(user),temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try {using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)) {JsonSerializer.Serialize(stream,next,Json);stream.Flush(true);}File.Move(temporary,path,true);}
            finally {if(File.Exists(temporary))File.Delete(temporary);}
            return next;
        }
    }
    private PlaybackSpeedState Read(Guid user) {
        string path=PathFor(user);if(!File.Exists(path))return new(false,100,0,null);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        var state=JsonSerializer.Deserialize<PlaybackSpeedState>(stream,Json)??throw new IOException("Invalid playback speed setting.");
        if(!state.Configured||state.Revision<1||state.SpeedPercent<50||state.SpeedPercent>200||state.SpeedPercent%5!=0)throw new IOException("Incompatible playback speed setting.");
        return state;
    }
    public static void Validate(int speedPercent) {if(speedPercent<50||speedPercent>200||speedPercent%5!=0)throw new ArgumentException("Playback speed must be from 50 to 200 percent in 5 percent steps.");}
}
