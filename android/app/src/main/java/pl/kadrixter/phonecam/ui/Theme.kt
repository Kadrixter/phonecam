package pl.kadrixter.phonecam.ui

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

object PcColors {
    val Background = Color(0xFF101214)
    val Surface = Color(0xFF1A1D21)
    val SurfaceHigh = Color(0xFF23272D)
    val Accent = Color(0xFF2B6CF0)
    val Ok = Color(0xFF3FB56B)
    val Warn = Color(0xFFE0A030)
    val Error = Color(0xFFE5484D)
    val Muted = Color(0xFF9AA3AD)
}

private val scheme = darkColorScheme(
    primary = PcColors.Accent,
    onPrimary = Color.White,
    secondary = Color(0xFF6E8BC0),
    background = PcColors.Background,
    onBackground = Color(0xFFE8EAED),
    surface = PcColors.Surface,
    onSurface = Color(0xFFE8EAED),
    surfaceVariant = PcColors.SurfaceHigh,
    onSurfaceVariant = PcColors.Muted,
    error = PcColors.Error,
)

@Composable
fun PhoneCamTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = scheme, content = content)
}
