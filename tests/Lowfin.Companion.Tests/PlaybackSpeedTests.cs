using Xunit;
namespace Lowfin.Companion.Tests;
public sealed class PlaybackSpeedTests : IDisposable {
    private readonly string path=Path.Combine(Path.GetTempPath(),"companion-speed-"+Guid.NewGuid().ToString("N"));
    public void Dispose(){if(Directory.Exists(path))Directory.Delete(path,true);}
    [Fact] public void PersistsAcrossRestartsWithoutMixingUsers(){
        var user=Guid.NewGuid();var other=Guid.NewGuid();var store=new PlaybackSpeedStore(path);
        Assert.False(store.Get(user).Configured);Assert.Equal(100,store.Get(user).SpeedPercent);
        var saved=store.Set(user,125);Assert.Equal(1,saved.Revision);
        var restarted=new PlaybackSpeedStore(path);Assert.Equal(saved,restarted.Get(user));Assert.False(restarted.Get(other).Configured);
        Assert.Equal(2,restarted.Set(user,150).Revision);Assert.Equal(150,restarted.Get(user).SpeedPercent);
    }
    [Theory][InlineData(0)][InlineData(49)][InlineData(101)][InlineData(205)]
    public void InvalidSpeedsCannotOverwriteSavedValues(int value){var user=Guid.NewGuid();var store=new PlaybackSpeedStore(path);store.Set(user,125);Assert.Throws<ArgumentException>(()=>store.Set(user,value));Assert.Equal(125,store.Get(user).SpeedPercent);}
    [Fact] public async Task ConcurrentWritesRetainMonotonicRevision(){var user=Guid.NewGuid();var store=new PlaybackSpeedStore(path);await Task.WhenAll(Enumerable.Range(0,20).Select(i=>Task.Run(()=>store.Set(user,100+i%3*5))));Assert.Equal(20,store.Get(user).Revision);}
}
