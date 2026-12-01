using Jellyfin.Database.Implementations.Entities;
using Lowfin.Companion;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using Moq;
using Xunit;

namespace Lowfin.Companion.Tests;

public sealed class SeriesPlaybackTests : IDisposable {
    private readonly string directory=Path.Combine(Path.GetTempPath(),"lowfin-series-"+Guid.NewGuid());
    private CompanionService Service()=>new(new CompanionStore(directory),Mock.Of<IUserDataManager>(),Mock.Of<ISessionManager>(),Mock.Of<ITranscodeManager>(),new ActionOrder());
    [Fact] public async Task PersistsAcrossDevicesAndRestartsWithoutOwningResume() {
        var user=new User("Example","auth","reset");var series=new Series {Id=Guid.NewGuid()};var service=Service();
        var initial=await service.GetSeries(user,series);Assert.False(initial.StopAtSeasonEnd);
        var saved=await service.UpdateSeries(user,series,new(initial.Revision,true));Assert.True(saved.StopAtSeasonEnd);
        Assert.True((await Service().GetSeries(user,series)).StopAtSeasonEnd);
        var record=new CompanionStore(directory).Read(user.Id,series.Id);Assert.Null(record.Rule);Assert.Null(record.Lease);Assert.False(record.ResumeOwned);Assert.Equal(0,record.ResumeTicks);
        Assert.Empty(new CompanionStore(directory).ResumeCandidates(user.Id));
        var disabled=await Service().UpdateSeries(user,series,new(saved.Revision,false));Assert.False(disabled.StopAtSeasonEnd);
    }
    [Fact] public async Task UsersAndSeriesAreIndependent() {
        var user=new User("Example","auth","reset");var other=new User("Another","auth","reset");var series=new Series {Id=Guid.NewGuid()};var service=Service();
        await service.UpdateSeries(user,series,new(0,true));
        Assert.False((await service.GetSeries(other,series)).StopAtSeasonEnd);
        Assert.False((await service.GetSeries(user,new Series {Id=Guid.NewGuid()})).StopAtSeasonEnd);
    }
    [Fact] public async Task StaleDeviceCannotOverwriteNewerChoice() {
        var user=new User("Example","auth","reset");var series=new Series {Id=Guid.NewGuid()};var service=Service();
        await service.UpdateSeries(user,series,new(0,true));
        await Assert.ThrowsAsync<ConflictException>(()=>service.UpdateSeries(user,series,new(0,false)));
        Assert.True((await service.GetSeries(user,series)).StopAtSeasonEnd);
    }
    public void Dispose(){if(Directory.Exists(directory))Directory.Delete(directory,true);}
}
