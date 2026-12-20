package pl.kadrixter.phonecam.protocol

/** Przykładowe capabilities do testów: tył (pełne możliwości) + ultrawide + przód. */
object TestCaps {
    val back = CameraCaps(
        id = "0", logicalId = "0", facing = "back", lens = "wide", label = "Tył – szeroki",
        focalLengthMm = 6.9f, sensorOrientation = 90,
        sizes = listOf(
            SizeCaps(3840, 2160, listOf(15, 24, 30)),
            SizeCaps(1920, 1080, listOf(15, 24, 30, 60)),
            SizeCaps(1280, 720, listOf(15, 24, 30, 60)),
            SizeCaps(640, 480, listOf(15, 24, 30)),
        ),
        fpsRanges = listOf(listOf(15, 30), listOf(30, 30), listOf(60, 60)),
        zoom = ZoomRange(1f, 10f),
        afModes = listOf("auto", "continuous", "manual"), minFocusDistance = 10f,
        manualSensor = true, isoRange = listOf(50, 3200), exposureNsRange = listOf(10_000L, 500_000_000L),
        evRange = listOf(-2f, 2f), evStep = 1f / 6f,
        awbModes = listOf("auto", "daylight", "cloudy", "incandescent", "fluorescent", "shade"),
        ois = true, eis = true, flash = true, hdr = true, nightExtension = false, nightScene = true,
    )
    val ultrawide = CameraCaps(
        id = "0:2", logicalId = "0", physicalId = "2", facing = "back", lens = "ultrawide", label = "Tył – ultrawide",
        sizes = listOf(SizeCaps(1920, 1080, listOf(15, 24, 30)), SizeCaps(1280, 720, listOf(15, 24, 30))),
        fpsRanges = listOf(listOf(15, 30), listOf(30, 30)),
        afModes = emptyList(), evRange = listOf(-2f, 2f), evStep = 0.5f, awbModes = listOf("auto"),
    )
    val front = CameraCaps(
        id = "1", logicalId = "1", facing = "front", lens = "wide", label = "Przód",
        sizes = listOf(SizeCaps(1920, 1080, listOf(15, 24, 30)), SizeCaps(1280, 720, listOf(15, 24, 30))),
        fpsRanges = listOf(listOf(15, 30), listOf(30, 30)),
        afModes = listOf("auto", "continuous"), evRange = listOf(-2f, 2f), evStep = 0.5f,
        awbModes = listOf("auto", "daylight"), eis = true,
    )
    val caps = Capabilities(
        cameras = listOf(back, ultrawide, front),
        codecs = listOf(CodecCaps("h264", 3840, 2160, true), CodecCaps("h265", 3840, 2160, true, main10 = true)),
        audio = AudioCaps(true, listOf("aac")),
    )
    val noAudio = caps.copy(audio = AudioCaps(false, emptyList()))
}
