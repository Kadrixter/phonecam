package pl.kadrixter.phonecam.ui

import android.view.SurfaceHolder
import android.view.SurfaceView
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import pl.kadrixter.phonecam.service.AppState

/**
 * Podgląd na żywo: SurfaceView, na który potok GL rysuje to samo, co idzie do PC.
 * Gdy podgląd jest wyłączony, SurfaceView w ogóle nie powstaje (nic się nie renderuje).
 */
@Composable
fun PreviewPane(enabled: Boolean, streaming: Boolean, aspect: Float) {
    val shape = RoundedCornerShape(12.dp)
    val mod = Modifier
        .fillMaxWidth()
        .heightIn(max = 360.dp)
        .aspectRatio(aspect.coerceIn(0.4f, 2.5f), matchHeightConstraintsFirst = true)
        .clip(shape)
        .background(Color.Black)
    if (!enabled || !streaming) {
        Box(mod, contentAlignment = Alignment.Center) {
            Text(
                if (!enabled) "Podgląd wyłączony – oszczędza baterię" else "Podgląd pojawi się po połączeniu z PC",
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                textAlign = TextAlign.Center,
                modifier = Modifier.padding(16.dp),
            )
        }
        return
    }
    val callback = remember { PreviewCallback() }
    DisposableEffect(Unit) {
        onDispose { callback.detach() }
    }
    AndroidView(
        modifier = mod,
        factory = { ctx -> SurfaceView(ctx).apply { holder.addCallback(callback) } },
    )
}

/** Przekazuje powierzchnię do potoku; surfaceDestroyed czeka, aż GL ją puści. */
private class PreviewCallback : SurfaceHolder.Callback {
    override fun surfaceCreated(holder: SurfaceHolder) {}

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        val s = holder.surface
        AppState.previewSurface.value = s
        AppState.core?.setPreviewSurface(s)
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) = detach()

    fun detach() {
        AppState.previewSurface.value = null
        AppState.core?.setPreviewSurface(null)
    }
}
