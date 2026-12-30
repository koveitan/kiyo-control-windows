using System.Text.Json;
using Kiyo.Core;
using K = Kiyo.Core.KiyoControls;

namespace Kiyo.Core.Tests;

public class CameraToolsTests
{
    private readonly FakeBackend _fake = new();
    private readonly ProfileStore _store = TestStore.Create();
    private readonly CameraController _controller;
    private readonly CameraTools _tools;

    public CameraToolsTests()
    {
        _fake.Stub(K.Zoom, cur: 150, min: 100, max: 400, def: 110);
        _fake.Stub(K.Pan, cur: 0, min: -10, max: 10);
        _fake.Stub(K.AutoExposure, cur: 8, def: 8);
        _fake.Stub(K.AutoFocus, cur: 1, def: 1);
        _fake.Stub(K.Focus, cur: 142, min: 1, max: 450, def: 1);
        _fake.Stub(K.AntiFlicker, cur: 2, min: 1, max: 2, def: 2); // like the Pro Ultra: no "off"
        _controller = new CameraController(_store, () => _fake);
        _controller.Poll();
        _tools = new CameraTools(_controller, () => Task.FromResult(new Photo([1, 2, 3], new VideoStats())));
    }

    private async Task<ToolResult> Run(string tool, string json = "{}") =>
        await _tools.RunAsync(tool, JsonDocument.Parse(json).RootElement);

    [Fact]
    public async Task ChangesAreLiveButNotSaved()
    {
        var r = await Run("change_settings", """{"settings": {"zoom": 200, "pan": 5, "hdr": "bright", "noiseReduction3D": true, "antiFlicker": "50Hz"}}""");
        Assert.False(r.IsError, r.Text);
        Assert.Equal(200, _controller.Values["zoom"]);
        Assert.Equal(5, _controller.Values["pan"]); // degrees on Windows
        Assert.Equal(1, _controller.Values["antiFlicker"]);
        Assert.Equal(RazerCommand.HdrMode.Bright, _controller.Razer.Hdr);
        Assert.True(_controller.IsDirty);
        Assert.Equal(150, _store.GetProfile("Default")!.Values["zoom"]);
        Assert.False((await Run("revert")).IsError);
        Assert.Equal(150, _controller.Values["zoom"]);
    }

    [Fact]
    public async Task RevertNamesWhatItCannotUndo()
    {
        await Run("change_settings", """{"settings": {"zoom": 200, "hdr": "dark"}}""");
        Assert.Contains("no saved value for hdr,", (await Run("revert")).Text);
        await Run("change_settings", """{"settings": {"hdr": "dark"}}""");
        await Run("save_profile");
        await Run("change_settings", """{"settings": {"hdr": "off"}}""");
        Assert.DoesNotContain("no saved value", (await Run("revert")).Text);
        Assert.Equal(RazerCommand.HdrMode.Dark, _controller.Razer.Hdr);
    }

    [Theory]
    [InlineData("""{"zoom": 200, "nope": 1}""")]
    [InlineData("""{"zoom": 200, "hdr": "maximum"}""")]
    [InlineData("""{"zoom": 200, "hdr": 1}""")]
    [InlineData("""{"zoom": 200, "mirror": 1}""")]
    [InlineData("""{"zoom": 200, "iso": 450, "autoExposure": false}""")]
    [InlineData("""{"zoom": true}""")]
    [InlineData("""{"zoom": 900}""")]
    [InlineData("""{"zoom": 1e300}""")]
    [InlineData("""{"zoom": 150.5}""")]
    [InlineData("""{"zoom": 200, "focus": 100}""")]
    [InlineData("""{"zoom": 200, "iso": 400}""")]
    [InlineData("""{"zoom": 200, "antiFlicker": "off"}""")]
    [InlineData("""{"zoom": 200, "exposureCompensation": 4}""")]
    [InlineData("{}")]
    [InlineData("3")]
    public async Task AMistakeChangesNothing(string settings)
    {
        var (writes, razer) = (_fake.SetLog.Count, _fake.RazerWrites.Count);
        Assert.True((await Run("change_settings", $$"""{"settings": {{settings}}}""")).IsError);
        Assert.Equal((writes, razer), (_fake.SetLog.Count, _fake.RazerWrites.Count));
    }

    [Fact]
    public async Task TurningAutoOffInTheSameCallAllowsManualValues()
    {
        var r = await Run("change_settings", """{"settings": {"iso": 400, "shutter": 50, "autoExposure": false, "autoFocus": false, "focus": 90}}""");
        Assert.False(r.IsError, r.Text);
        Assert.Equal(20_000, _controller.Razer.ShutterMicroseconds);
        Assert.Equal(90, _controller.Values["focus"]);
        Assert.Contains(_fake.RazerWrites, w => w.SequenceEqual(RazerCommand.Iso(400)));
    }

    [Fact]
    public async Task ManualMjpegWithoutALevelShowsTheOneItSends()
    {
        Assert.False((await Run("change_settings", """{"settings": {"mjpegQuality": "manual"}}""")).IsError);
        Assert.Equal(RazerSettings.DefaultMjpegLevel, _controller.Razer.MjpegLevel);
    }

    [Fact]
    public async Task SavesToTheActiveOrANewProfile()
    {
        await Run("change_settings", """{"settings": {"zoom": 200}}""");
        Assert.False((await Run("save_profile", """{"name": "Video"}""")).IsError);
        Assert.Equal("Video", _controller.ActiveProfile);
        Assert.Equal(150, _store.GetProfile("Default")!.Values["zoom"]);
        Assert.True((await Run("save_profile", """{"name": "Default"}""")).IsError); // never overwrites another profile
        Assert.False((await Run("switch_profile", """{"name": "Default"}""")).IsError);
        Assert.True((await Run("switch_profile", """{"name": "Nope"}""")).IsError);
    }

    [Fact]
    public async Task PhotoAndSettings()
    {
        Assert.Equal([1, 2, 3], (await Run("take_photo")).Jpeg!);
        var text = (await Run("get_settings")).Text;
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("Kiyo Pro Ultra", doc.RootElement.GetProperty("camera").GetString());
        var settings = doc.RootElement.GetProperty("settings");
        Assert.Equal("unknown", settings.GetProperty("noiseReduction3D").GetProperty("value").GetString());
        Assert.Equal(150, settings.GetProperty("zoom").GetProperty("value").GetInt32());
        Assert.Equal("60Hz", settings.GetProperty("antiFlicker").GetProperty("value").GetString());
    }

    [Fact]
    public async Task AFailedPhotoSaysWhy()
    {
        var tools = new CameraTools(_controller, () => throw new PhotoException("lens cap on"));
        var r = await tools.RunAsync("take_photo", default);
        Assert.True(r.IsError);
        Assert.Contains("lens cap on", r.Text);
    }

    [Fact]
    public async Task ProblemsGoToTheAssistantAndOlderOnesStayInTheWindow()
    {
        _controller.LastError = "older";
        _fake.Failing.Add("zoom");
        var r = await Run("change_settings", """{"settings": {"zoom": 200}}""");
        Assert.True(r.IsError);
        Assert.Contains("Zoom", r.Text);
        Assert.Equal("older", _controller.LastError);
    }

    [Fact]
    public async Task OtherModelsHaveNoRazerSettings()
    {
        var x = new FakeBackend(KiyoDevice.KiyoX);
        x.Stub(K.Zoom, 150, 100, 400);
        x.Stub(K.AntiFlicker, 2, 0, 2);
        var c = new CameraController(TestStore.Create(), () => x);
        c.Poll();
        var tools = new CameraTools(c, () => throw new PhotoException(""));
        Assert.True((await tools.RunAsync("change_settings", JsonDocument.Parse("""{"settings": {"hdr": "dark"}}""").RootElement)).IsError);
        Assert.Empty(x.RazerWrites);
    }

    [Fact]
    public async Task NoCamera()
    {
        var c = new CameraController(_store, () => null);
        Assert.True((await new CameraTools(c, () => throw new PhotoException("")).RunAsync("get_settings", default)).IsError);
    }
}

public class McpServerTests
{
    private readonly McpServer _server = new("1", (tool, _) => new ToolResult(tool, tool == "take_photo" ? [255] : null));

    private JsonElement Ask(string json)
    {
        var reply = _server.Handle(json);
        Assert.NotNull(reply);
        Assert.DoesNotContain('\n', reply);
        return JsonDocument.Parse(reply).RootElement;
    }

    [Fact]
    public void Handshake()
    {
        var r = Ask("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal("2025-03-26", r.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal(1, r.GetProperty("id").GetInt32());
        Assert.Null(_server.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
    }

    [Fact]
    public void ListsTools()
    {
        var r = Ask("""{"jsonrpc":"2.0","id":"a","method":"tools/list"}""");
        Assert.Equal("a", r.GetProperty("id").GetString());
        var tools = r.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(6, tools.Count);
        Assert.All(tools, t => Assert.Equal("object", t.GetProperty("inputSchema").GetProperty("type").GetString()));
    }

    [Fact]
    public void PhotoBecomesAnImage()
    {
        var r = Ask("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"take_photo"}}""");
        Assert.Equal("/w==", r.GetProperty("result").GetProperty("content").EnumerateArray().Last().GetProperty("data").GetString());
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("[]")]
    [InlineData("""{"id":3,"method":"nope"}""")]
    [InlineData("""{"id":3,"method":"tools/call"}""")]
    [InlineData("""{"id":3,"method":"tools/call","params":{"name":"nope"}}""")]
    public void Errors(string json) => Assert.True(Ask(json).TryGetProperty("error", out _));

    [Fact]
    public void RequestsSurviveTheTripToTheApp()
    {
        var r = ToolRequest.Decode(ToolRequest.Encode("switch_profile", JsonDocument.Parse("""{"name":"Zoë"}""").RootElement))!;
        Assert.Equal("switch_profile", r.Tool);
        Assert.Equal("Zoë", r.Arguments.GetProperty("name").GetString());
        Assert.Null(ToolRequest.Decode([1, 2, 3]));
    }
}

public class VideoStatsTests
{
    private const int Size = VideoStats.Blocks * VideoStats.SamplesPerBlock;

    private static VideoStats Stats(Func<int, int, int> frame)
    {
        var s = new VideoStats();
        for (var f = 0; f < 20; f++) s.Add(Enumerable.Range(0, Size).Select(i => (byte)frame(f, i)).ToArray());
        return s;
    }

    [Fact]
    public void StillPictureIsClean()
    {
        var s = Stats((_, i) => 100 + i % 7);
        Assert.Equal((0.0, 0.0, 20), (s.Grain, s.Flicker, s.Frames));
    }

    [Fact]
    public void GrainIsNotFlicker()
    {
        var s = Stats((f, i) => 100 + (f + i) % 2 * 4);
        Assert.Equal(4, s.Grain);
        Assert.True(s.Flicker < 0.1);
    }

    [Fact]
    public void MovementInPartOfThePictureIsNotGrain() =>
        Assert.Equal(1, Stats((f, i) => i < Size / 2 ? (f * 37 + i) % 200 : 100 + (f + i) % 2).Grain);

    [Fact]
    public void Flicker() => Assert.True(Stats((f, _) => f % 2 == 0 ? 100 : 110).Flicker > 5);

    [Fact]
    public void SamplesGreenAcrossThePicture()
    {
        // 240x140: every block is 10x10 pixels. Green counts up per block; the other channels must not matter.
        var bgra = new byte[240 * 140 * 4];
        for (var y = 0; y < 140; y++)
        for (var x = 0; x < 240; x++)
            bgra[(y * 240 + x) * 4 + 1] = (byte)((y / 10 * 24 + x / 10) % 251);
        var samples = VideoStats.Sample(bgra, 240, 140);
        for (var b = 0; b < VideoStats.Blocks; b++)
            Assert.All(samples.Skip(b * 64).Take(64), v => Assert.Equal(b % 251, v));
    }
}
