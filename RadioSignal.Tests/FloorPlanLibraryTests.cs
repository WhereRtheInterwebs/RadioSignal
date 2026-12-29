using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>The RF Calculator's saved floor plans, as the page and the Capture Vault use them.</summary>
public class FloorPlanLibraryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("RadioSignal_Plans_").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string House = """
        {"version":1,"image":"data:image/png;base64,AAAA","w":800,"h":600,"mpp":0.02,
         "walls":[{"x1":0,"y1":0,"x2":5,"y2":0,"type":"stud"},{"x1":5,"y1":0,"x2":5,"y2":5,"type":"brick"}],
         "transmitters":[{"id":1,"name":"Router","x":1,"y":1,"powerDbm":20,"gainDbi":2,"hz":2450000000}],
         "readings":[{"id":1,"x":3,"y":3,"dbm":-60,"txId":null}]}
        """;

    private Task<string> Save(string name, string json) =>
        FloorPlanLibrary.SaveAsync(name, new MemoryStream(Encoding.UTF8.GetBytes(json)), _dir);

    [Fact]
    public async Task SavedPlans_AreListedWithWhatTheyHold()
    {
        await Save("Office.plan", """{"version":1,"image":null,"w":1000,"h":750,"mpp":null}""");
        await Save("House.plan", House);

        Assert.Equal(["House.plan", "Office.plan"], FloorPlanLibrary.ListNames(_dir));
        var house = FloorPlanLibrary.List(_dir).Single(p => p.FileName == "House.plan");
        Assert.Null(house.Error);
        Assert.True(house.HasImage);
        Assert.Equal(2, house.WallCount);
        Assert.Equal(1, house.ReadingCount);
        Assert.Equal("Router", house.Transmitters.Single().Name);
        Assert.Equal(2.45e9, house.CommonHz);
        var office = FloorPlanLibrary.List(_dir).Single(p => p.FileName == "Office.plan");
        Assert.False(office.HasImage);
        Assert.Null(office.MetresPerPixel);
        Assert.Null(office.CommonHz);
    }

    [Fact]
    public async Task SavingAgain_ReplacesThePlan_AndTheListSeesIt()
    {
        await Save("House.plan", House);
        Assert.Equal(2, FloorPlanLibrary.List(_dir).Single().WallCount);

        await Save("House.plan", """{"version":1,"walls":[]}""");

        Assert.Equal(0, FloorPlanLibrary.List(_dir).Single().WallCount);
    }

    [Theory]
    [InlineData("{\"version\":1,\"walls\":[")]
    [InlineData("{\"walls\":[]}")]
    [InlineData("[]")]
    public async Task ABadSave_LeavesTheOldPlanAndNoLitter(string json)
    {
        string path = await Save("House.plan", House);

        await Assert.ThrowsAsync<InvalidDataException>(() => Save("House.plan", json));

        Assert.Equal(House, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void AnUnreadableFile_IsStillListed()
    {
        File.WriteAllText(Path.Combine(_dir, "broken.plan"), "nope");
        Assert.NotNull(FloorPlanLibrary.List(_dir).Single().Error);
    }

    [Theory]
    [InlineData(" House ", "House.plan")]
    [InlineData("House.PLAN", "House.plan")]
    [InlineData("Flat 2.5", "Flat 2.5.plan")]
    [InlineData("", null)]
    [InlineData(".plan", null)]
    [InlineData("a/b", null)]
    public void FileNameFor_TakesTheNameAsTyped(string name, string? expected) =>
        Assert.Equal(expected, FloorPlanLibrary.FileNameFor(name, out _));

    [Fact]
    public async Task Rename_MovesTheFile_ButNeverOntoAnother()
    {
        string house = await Save("House.plan", House);
        await Save("Office.plan", House);

        Assert.False(FloorPlanLibrary.TryRename(house, "office", out _, out string error));
        Assert.Contains("already exists", error);
        Assert.True(FloorPlanLibrary.TryRename(house, "Home", out string renamed, out _));
        Assert.Equal("Home.plan", Path.GetFileName(renamed));
        Assert.True(FloorPlanLibrary.TryRename(renamed, "HOME", out renamed, out _));
        Assert.Equal(["HOME.plan", "Office.plan"], FloorPlanLibrary.ListNames(_dir));
    }

    [Fact]
    public async Task ResolvePath_OnlyFindsPlansInTheFolder()
    {
        string path = await Save("House.plan", House);
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "x");

        Assert.Equal(path, FloorPlanLibrary.ResolvePath("../elsewhere/House.plan", _dir));
        Assert.Null(FloorPlanLibrary.ResolvePath("secret.txt", _dir));
        Assert.Null(FloorPlanLibrary.ResolvePath("missing.plan", _dir));
    }

    [Fact]
    public async Task JsonForReading_LeavesTheImageDataOut()
    {
        string json = FloorPlanLibrary.ReadJsonWithoutImage(await Save("House.plan", House));
        Assert.DoesNotContain("AAAA", json);
        Assert.Contains("Router", json);
    }
}
