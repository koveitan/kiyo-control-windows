using System.Text.Json;
using Kiyo.Core;
using K = Kiyo.Core.KiyoControls;

namespace Kiyo.Core.Tests;

/// <summary>HDR, MJPEG quality, lens correction and firmware, as in the Mac tests of 0.9.0.</summary>
public class StreamSettingTests
{
    private readonly FakeBackend _fake = new();
    private readonly ProfileStore _store = TestStore.Create();

    public StreamSettingTests()
    {
        _fake.Stub(K.Zoom, cur: 150, min: 100, max: 400, def: 110);
        _fake.Stub(K.AutoExposure, cur: 8, def: 8);
    }

    private CameraController Connected()
    {
        var c = new CameraController(_store, () => _fake, [K.Zoom, K.AutoExposure]);
        c.Poll();
        return c;
    }

    private string[] Writes => _fake.RazerWrites.Select(RazerCommand.Hex).ToArray();

    [Fact]
    public void HdrBytes()
    {
        Assert.Equal(["ff02000000000000"], RazerCommand.Hdr(RazerCommand.HdrMode.Off).Select(RazerCommand.Hex));
        Assert.Equal(["ff02010000000000", "ff07000000000000"], RazerCommand.Hdr(RazerCommand.HdrMode.Dark).Select(RazerCommand.Hex));
        Assert.Equal(["ff02010000000000", "ff07010000000000"], RazerCommand.Hdr(RazerCommand.HdrMode.Bright).Select(RazerCommand.Hex));
    }

    [Fact]
    public void MjpegSendsTheLevelOnlyInManual()
    {
        string[] Sent(RazerCommand.MjpegMode mode) =>
            new RazerSettings { Mjpeg = mode, MjpegLevel = 70 }.Commands(false).Select(RazerCommand.Hex).ToArray();
        Assert.Equal(["c00e090000000000", "c00e0b4600000000"], Sent(RazerCommand.MjpegMode.Manual));
        Assert.Equal(["c00e090100000700"], Sent(RazerCommand.MjpegMode.Quality));
        Assert.Equal(["c00e090100000500"], Sent(RazerCommand.MjpegMode.Performance));
        Assert.Equal("c00e0b5a00000000", RazerCommand.Hex(RazerCommand.MjpegLevel(200))); // clamped
    }

    [Fact]
    public void FirmwareVersionUsesRazersNumbering()
    {
        Assert.Equal("c003010000000000", RazerCommand.Hex(RazerCommand.ReadFirmware()));
        Assert.Equal("1.0.6.1", RazerCommand.FirmwareVersion([0, 0, 1, 0, 6, 1, 0, 0]));
        Assert.Null(RazerCommand.FirmwareVersion(new byte[8]));
        Assert.Null(RazerCommand.FirmwareVersion([]));
    }

    [Fact]
    public void FirmwareIsOnlyAskedOnRequestAndOnlyFromTheProUltra()
    {
        _fake.Reply = [0, 0, 1, 0, 6, 1, 0, 0];
        var c = Connected();
        Assert.Empty(_fake.RazerWrites); // connecting sends nothing by itself
        Assert.Equal("8.21", c.FirmwareVersion);
        c.ReadFirmware();
        Assert.Equal("1.0.6.1", c.FirmwareVersion);

        var pro = new FakeBackend(KiyoDevice.KiyoPro);
        Assert.Null(pro.RazerFirmware());
        Assert.Empty(pro.RazerWrites);
    }

    [Fact]
    public void ChoosingFocusModeShowsLightingAsStandard()
    {
        var c = Connected();
        c.SetRazer(r => r.FaceFocus = true);
        Assert.False(c.Razer.StylizedLighting);
        Assert.Equal([RazerCommand.Hex(RazerCommand.Focus(true, false))], Writes);
    }

    [Fact]
    public void StreamSettingsAreSentWhileTheVideoIsStopped()
    {
        var c = Connected();
        int stops = 0, before = -1, after = -1;
        c.WithStreamStopped = body =>
        {
            stops++;
            before = _fake.RazerWrites.Count;
            body();
            after = _fake.RazerWrites.Count;
            return true;
        };
        c.SetRazer(r => r.Mirror = true);
        Assert.Equal(0, stops);
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Dark);
        Assert.Equal((1, 1, 3), (stops, before, after));
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Bright); // on and room are always sent together
        Assert.Equal(["ff02010000000000", "ff07010000000000"], Writes[^2..]);
        Assert.Equal(2, stops);
    }

    [Fact]
    public void VideoIsOnlyInterruptedForRealChanges()
    {
        var c = Connected();
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Dark);
        c.Save();
        var stops = 0;
        c.WithStreamStopped = body => { stops++; body(); return true; };
        c.Revert();
        Assert.Equal(0, stops);
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Off);
        c.Revert();
        Assert.Equal(2, stops);
        Assert.Equal(["ff02010000000000", "ff07000000000000"], Writes[^2..]);
        c.Reapply(); // after sleep the camera may have lost them
        Assert.Equal(3, stops);
    }

    [Fact]
    public void AVideoThatDoesNotStopIsReportedAndRetried()
    {
        var c = Connected();
        c.WithStreamStopped = _ => false;
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Dark);
        Assert.Empty(_fake.RazerWrites);
        Assert.NotNull(c.LastError);
        c.WithStreamStopped = body => { body(); return true; };
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Dark); // choosing it again sends it
        Assert.Equal(2, _fake.RazerWrites.Count);
    }

    [Fact]
    public void UnpluggingWhileSendingSeveralCommandsDisconnects()
    {
        _store.Save(new Profile
        {
            Name = "Many", Values = new() { ["zoom"] = 150 },
            Razer = new RazerSettings { Mirror = true, NoiseReduction3D = true, Hdr = RazerCommand.HdrMode.Dark },
        });
        var c = Connected();
        _fake.RazerUnplugged = true;
        c.SwitchProfile("Many");
        Assert.False(c.Connected);
        Assert.NotNull(c.LastError);
    }

    [Fact]
    public void ResetTurnsHdrOff()
    {
        var c = Connected();
        c.SetRazer(r => r.Hdr = RazerCommand.HdrMode.Bright);
        c.ResetAll();
        Assert.Equal(RazerCommand.HdrMode.Off, c.Razer.Hdr);
        Assert.Contains("ff02000000000000", Writes);
    }

    [Fact]
    public void ProfilesUseTheMacNames()
    {
        var json = JsonSerializer.Serialize(new RazerSettings { Hdr = RazerCommand.HdrMode.Dark, Mjpeg = RazerCommand.MjpegMode.Manual, MjpegLevel = 70 }, Profile.Json);
        Assert.Contains("\"hdr\": \"dark\"", json);
        Assert.Contains("\"mjpeg\": \"manual\"", json);
        Assert.Contains("\"mjpegLevel\": 70", json);
        Assert.Equal(RazerCommand.HdrMode.Bright, JsonSerializer.Deserialize<RazerSettings>("""{"hdr":"bright"}""", Profile.Json)!.Hdr);
    }

    [Fact]
    public void ChoppyFrameRatesAreLeftOut()
    {
        Assert.Equal([new VideoMode(1920, 1080, 30), new VideoMode(1920, 1080, 24)],
            VideoMode.Options([(1920, 1080, 5), (1920, 1080, 24), (1920, 1080, 30), (1920, 1080, 15)]));
        // A size with only slow rates keeps its fastest.
        Assert.Equal([new VideoMode(3840, 2160, 15)], VideoMode.Options([(3840, 2160, 15), (3840, 2160, 5)]));
    }
}
