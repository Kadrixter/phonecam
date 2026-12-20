using System.Text.Json.Nodes;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Protocol.Tests;

public class JsonTests
{
    private const string CapabilitiesExample = """
        {"v":1,"type":"capabilities","re":3,
         "cameras":[{
            "id":"0", "logical_id":"0", "physical_id":null,
            "facing":"back", "lens":"wide", "label":"Tył – szeroki",
            "focal_length_mm":6.9, "sensor_orientation":90,
            "sizes":[{"w":1920,"h":1080,"fps":[15,24,30,60]},{"w":1280,"h":720,"fps":[15,24,30,60]}],
            "fps_ranges":[[15,30],[30,30],[60,60]],
            "zoom":{"min":1.0,"max":10.0},
            "af_modes":["auto","continuous","manual"], "min_focus_distance":10.0,
            "manual_sensor":true, "iso_range":[50,3200], "exposure_ns_range":[10000,500000000],
            "ev_range":[-2.0,2.0], "ev_step":0.1667,
            "awb_modes":["auto","daylight","cloudy","incandescent","fluorescent","shade"],
            "ois":true, "eis":true, "flash":true,
            "hdr":true, "night_extension":false, "night_scene":true
         }],
         "codecs":[{"name":"h264","max_w":3840,"max_h":2160,"hw":true},{"name":"h265","max_w":3840,"max_h":2160,"hw":true,"main10":true}],
         "audio":{"available":true,"codecs":["aac"]},
         "features":{"screen_off":true,"thermal":true,"battery_saver":true,"tap_focus":true}}
        """;

    [Fact]
    public void StreamParams_UsesSnakeCaseAndOmitsNulls()
    {
        var p = new StreamParams { CameraId = "0:2", KeyframeInterval = 0.5, ScreenOffS = 10, ExposureNs = 1_000_000, BatterySaver = true };
        var json = ProtocolJson.Serialize(p);
        var node = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(5, node.Count);
        Assert.Equal("0:2", (string?)node["camera_id"]);
        Assert.Equal(0.5, (double)node["keyframe_interval"]!);
        Assert.Equal(10, (int)node["screen_off_s"]!);
        Assert.Equal(1_000_000, (long)node["exposure_ns"]!);
        Assert.True((bool)node["battery_saver"]!);
    }

    [Fact]
    public void StreamParams_DefaultRoundTrip()
    {
        var json = ProtocolJson.Serialize(StreamParams.Default);
        var back = ProtocolJson.Deserialize<StreamParams>(json)!;
        Assert.Equal(StreamParams.Default, back);
        Assert.Contains("\"af_mode\":\"continuous\"", json);
        Assert.Contains("\"manual_exposure\":false", json);
    }

    [Fact]
    public void StreamParams_DefaultMatchesPhone()
    {
        var d = StreamParams.Default;
        Assert.Equal("0", d.CameraId);
        Assert.Equal(1920, d.Width);
        Assert.Equal(1080, d.Height);
        Assert.Equal(30, d.Fps);
        Assert.Equal("h264", d.Codec);
        Assert.Equal(8_000_000, d.Bitrate);
        Assert.Equal(1.0, d.KeyframeInterval);
        Assert.Equal("continuous", d.AfMode);
        Assert.Equal(0, d.Ev);
        Assert.Equal("auto", d.Awb);
        Assert.Equal(1.0, d.Zoom);
        Assert.True(d.Stabilization);
        Assert.Equal(5, d.ScreenOffS);
        Assert.True(d.Preview);
        Assert.False(d.Torch);
        Assert.False(d.Hdr);
        Assert.False(d.Night);
        Assert.False(d.Audio);
        Assert.Equal(0, d.Rotation);
    }

    [Fact]
    public void HorizonLock_SnakeCaseInParamsAndFeatures()
    {
        Assert.Equal("""{"horizon_lock":true}""", ProtocolJson.Serialize(new StreamParams { HorizonLock = true }));
        Assert.False(StreamParams.Default.HorizonLock);
        Assert.True(StreamParams.Default.Merge(new StreamParams { HorizonLock = true }).HorizonLock);
        var caps = ProtocolJson.Deserialize<Capabilities>("""{"cameras":[],"codecs":[],"audio":{"available":false,"codecs":[]},"features":{"horizon_lock":true}}""")!;
        Assert.True(caps.Features.HorizonLock);
        var old = ProtocolJson.Deserialize<Capabilities>("""{"cameras":[],"codecs":[],"audio":{"available":false,"codecs":[]}}""")!;
        Assert.False(old.Features.HorizonLock);
    }

    [Fact]
    public void StreamParams_IgnoresUnknownFields()
    {
        var p = ProtocolJson.Deserialize<StreamParams>("""{"fps":60,"nowe_pole":{"a":[1,2]},"zoom":2.5}""")!;
        Assert.Equal(60, p.Fps);
        Assert.Equal(2.5, p.Zoom);
        Assert.Null(p.Width);
    }

    [Fact]
    public void StreamParams_MergeAndDiff()
    {
        var merged = StreamParams.Default.Merge(new StreamParams { Fps = 60, Torch = true });
        Assert.Equal(60, merged.Fps);
        Assert.True(merged.Torch);
        Assert.Equal(1920, merged.Width);
        Assert.Same(StreamParams.Default, StreamParams.Default.Merge(null));

        var diff = StreamParams.Default.DiffTo(merged);
        Assert.Equal(new StreamParams { Fps = 60, Torch = true }, diff);
        Assert.True(StreamParams.Default.DiffTo(StreamParams.Default).IsEmpty);
        Assert.True(new StreamParams { Fps = 60 }.RequiresReconfigure);
        Assert.False(new StreamParams { Bitrate = 1 }.RequiresReconfigure);
    }

    [Fact]
    public void Capabilities_ParsesSpecExample()
    {
        var env = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(CapabilitiesExample));
        Assert.Equal("capabilities", env.Type);
        Assert.Equal(3, env.Re);
        var caps = env.As<Capabilities>();
        var cam = Assert.Single(caps.Cameras);
        Assert.Equal("0", cam.Id);
        Assert.Null(cam.PhysicalId);
        Assert.Equal("Tył – szeroki", cam.Label);
        Assert.Equal(6.9, cam.FocalLengthMm);
        Assert.Equal(90, cam.SensorOrientation);
        Assert.Equal(2, cam.Sizes.Count);
        Assert.Equal(new[] { 15, 24, 30, 60 }, cam.FpsFor(1920, 1080));
        Assert.Empty(cam.FpsFor(640, 480));
        Assert.Equal(3, cam.FpsRanges.Count);
        Assert.Equal(new[] { 60, 60 }, cam.FpsRanges[2]);
        Assert.Equal(10.0, cam.Zoom.Max);
        Assert.Contains("manual", cam.AfModes);
        Assert.True(cam.SupportsManualFocus);
        Assert.Equal(new[] { 50, 3200 }, cam.IsoRange);
        Assert.Equal(new long[] { 10000, 500000000 }, cam.ExposureNsRange);
        Assert.Equal(new[] { -2.0, 2.0 }, cam.EvRange);
        Assert.Equal(0.1667, cam.EvStep);
        Assert.Equal(6, cam.AwbModes.Count);
        Assert.True(cam.Ois && cam.Eis && cam.Flash && cam.Hdr && cam.NightScene);
        Assert.False(cam.NightExtension);
        Assert.True(cam.SupportsNight);
        Assert.Equal(2, caps.Codecs.Count);
        Assert.True(caps.FindCodec("h265")!.Main10);
        Assert.False(caps.FindCodec("h264")!.Main10);
        Assert.True(caps.Audio.Available);
        Assert.Equal(new[] { "aac" }, caps.Audio.Codecs);
        Assert.True(caps.Features.TapFocus);
    }

    [Fact]
    public void Capabilities_BuildMessageRoundTrip()
    {
        var caps = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(CapabilitiesExample)).As<Capabilities>();
        var bytes = ProtocolJson.BuildMessage(MessageTypes.Capabilities, caps, re: 9);
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("{\"v\":1,\"type\":\"capabilities\",\"re\":9,", text);
        var env = ControlEnvelope.Parse(bytes);
        Assert.Equal(9, env.Re);
        Assert.Equal("0", env.As<Capabilities>().Cameras[0].Id);
    }

    [Fact]
    public void Hello_SerializesInSpecOrder()
    {
        var hello = new HelloMessage
        {
            Id = 1,
            Client = new ClientInfo { Name = "Mój PC", AppVersion = "1.0.0", Id = "abc" },
        };
        var json = ProtocolJson.Serialize(hello);
        Assert.StartsWith("{\"v\":1,\"type\":\"hello\",\"id\":1,\"min_v\":1,\"max_v\":1,\"client\":{", json);
        Assert.Contains("\"app_version\":\"1.0.0\"", json);
        Assert.Contains("\"platform\":\"windows\"", json);
        Assert.DoesNotContain("\"re\"", json);
    }

    [Fact]
    public void HelloOk_ParsesSpecExample()
    {
        var json = """
            {"v":1,"type":"hello_ok","re":1,
             "server":{"name":"Pixel 8","model":"Pixel 8","manufacturer":"Google","android":"15","sdk":35,"app_version":"1.0.0","id":"uuid-1"},
             "auth":"trusted","session_token":"AAECAwQFBgcICQoLDA0ODw==",
             "params":{"camera_id":"0","width":1280,"height":720,"fps":30},"cos_nowego":true}
            """;
        var ok = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(json)).As<HelloOkMessage>();
        Assert.Equal("Pixel 8", ok.Server.DisplayName);
        Assert.Equal(35, ok.Server.Sdk);
        Assert.Equal("uuid-1", ok.Server.Id);
        Assert.Equal(AuthModes.Trusted, ok.Auth);
        Assert.Equal(16, Convert.FromBase64String(ok.SessionToken).Length);
        Assert.Equal(1280, ok.Params!.Width);
        Assert.Null(ok.ServerProof);
    }

    [Fact]
    public void Error_ParsesCode()
    {
        var json = """{"v":1,"type":"error","re":7,"code":"unsupported_param","message":"Ta kamera nie obsługuje 120 FPS","param":"fps"}""";
        var env = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.True(env.IsError);
        var e = env.As<ErrorMessage>();
        Assert.Equal(ProtocolErrorCode.UnsupportedParam, ProtocolErrorCodes.Parse(e.Code));
        Assert.Equal("fps", e.Param);
        Assert.Equal(ProtocolErrorCode.Unknown, ProtocolErrorCodes.Parse("cos_nowego"));
        Assert.Equal("pin_invalid", ProtocolErrorCodes.ToWire(ProtocolErrorCode.PinInvalid));
    }

    [Fact]
    public void ParamsOk_Parses()
    {
        var json = """{"v":1,"type":"params_ok","re":9,"applied":{"fps":15,"night":true},"reconfigured":true,"warnings":["Tryb nocny: rozszerzenie niedostępne"]}""";
        var m = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(json)).As<ParamsOkMessage>();
        Assert.True(m.Reconfigured);
        Assert.Equal(15, m.Applied!.Fps);
        Assert.Single(m.Warnings!);
    }

    [Theory]
    [InlineData("""{"v":1,"type":"event","event":"thermal","status":"severe","battery_temp_c":44.5,"action":"reduced","message":"Gorąco"}""", typeof(ThermalEvent))]
    [InlineData("""{"v":1,"type":"event","event":"params_changed","params":{"fps":24},"reason":"thermal"}""", typeof(ParamsChangedEvent))]
    [InlineData("""{"v":1,"type":"event","event":"camera_error","code":"camera_in_use","message":"Zajęta","recoverable":true}""", typeof(CameraErrorEvent))]
    [InlineData("""{"v":1,"type":"event","event":"stream_state","state":"streaming"}""", typeof(StreamStateEvent))]
    [InlineData("""{"v":1,"type":"event","event":"battery","level":55,"charging":true,"temp_c":31.2}""", typeof(BatteryEvent))]
    [InlineData("""{"v":1,"type":"event","event":"screen","state":"blackout"}""", typeof(ScreenEvent))]
    [InlineData("""{"v":1,"type":"event","event":"pairing_pin_changed"}""", typeof(PairingPinChangedEvent))]
    [InlineData("""{"v":1,"type":"event","event":"cos_przyszlego"}""", typeof(UnknownPhoneEvent))]
    public void Events_AreTyped(string json, Type expected)
    {
        var m = ControlEnvelope.Parse(System.Text.Encoding.UTF8.GetBytes(json)).As<EventMessage>();
        Assert.IsType(expected, PhoneEvent.From(m));
    }

    [Fact]
    public void ThermalEvent_Details()
    {
        var m = ControlEnvelope.Parse("""{"v":1,"type":"event","event":"thermal","status":"moderate","battery_temp_c":41.0,"action":"reduced"}"""u8.ToArray())
            .As<EventMessage>();
        var t = (ThermalEvent)PhoneEvent.From(m);
        Assert.Equal(ThermalStatus.Moderate, t.Status);
        Assert.Equal(41.0, t.BatteryTempC);
        Assert.True(t.IsWarning);
        Assert.Contains("nagrzewa", t.DisplayText);

        var b = (BatteryEvent)PhoneEvent.From(ControlEnvelope.Parse("""{"v":1,"type":"event","event":"battery","level":12,"charging":false}"""u8.ToArray()).As<EventMessage>());
        Assert.Equal(12, b.Level);
        Assert.False(b.Charging);
        Assert.Null(b.TempC);
    }

    [Fact]
    public void Announce_ParsesStringId()
    {
        var json = """{"v":1,"type":"announce","name":"Pixel 8","model":"Pixel 8","id":"5b0c-uuid","control_port":47100,"video_port":47101,"tls":true,"fingerprint":"ABCDEF","app_version":"1.0.0","busy":false}""";
        var a = ProtocolJson.Deserialize<AnnounceMessage>(json)!;
        Assert.Equal("5b0c-uuid", a.Id);
        Assert.Equal(47101, a.VideoPort);
        Assert.True(a.Tls);
        Assert.Equal("""{"v":1,"type":"discover","client":"PhoneCam-PC"}""", ProtocolJson.Serialize(new DiscoverMessage()));
    }

    [Fact]
    public void SetParams_SerializesOnlyPatch()
    {
        var json = ProtocolJson.Serialize(new SetParamsMessage { Id = 4, Params = new StreamParams { Bitrate = 4_000_000 }, Source = ParamSources.Abr });
        Assert.Equal("""{"v":1,"type":"set_params","id":4,"params":{"bitrate":4000000},"source":"abr"}""", json);
    }
}
