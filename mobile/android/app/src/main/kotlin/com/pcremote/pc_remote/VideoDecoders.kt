package com.pcremote.pc_remote

import android.media.MediaCodec
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import io.flutter.view.TextureRegistry
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * H.264 screen video from the PC, decoded by the phone's hardware decoder (MediaCodec) straight into a
 * Flutter texture. Channel "pcremote/video":
 *   supported()                 -> Boolean
 *   create()                    -> texture id
 *   feed(id, data, w, h, key)   -> true, or false when the decoder needs a keyframe (ask the PC for one)
 *   release(id)
 */
class VideoDecoders(private val textures: TextureRegistry) : MethodChannel.MethodCallHandler {
    companion object {
        const val CHANNEL = "pcremote/video"
        private const val MIME = "video/avc"
    }

    private val decoders = HashMap<Long, Decoder>()
    private val main = Handler(Looper.getMainLooper())

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "supported" -> result.success(hasDecoder())
            "create" -> {
                val producer = textures.createSurfaceProducer()
                val d = Decoder(producer, main)
                decoders[producer.id()] = d
                result.success(producer.id())
            }
            "feed" -> {
                val d = decoders[(call.argument<Number>("id") ?: -1).toLong()]
                if (d == null) { result.success(false); return }
                val data = call.argument<ByteArray>("data")!!
                val w = call.argument<Int>("w") ?: 0
                val h = call.argument<Int>("h") ?: 0
                val key = call.argument<Boolean>("key") ?: false
                d.feed(data, w, h, key) { ok -> main.post { result.success(ok) } }
            }
            "release" -> {
                decoders.remove((call.argument<Number>("id") ?: -1).toLong())?.release()
                result.success(null)
            }
            else -> result.notImplemented()
        }
    }

    fun releaseAll() {
        decoders.values.forEach { it.release() }
        decoders.clear()
    }

    private fun hasDecoder(): Boolean = try {
        MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.any { info ->
            !info.isEncoder && info.supportedTypes.any { it.equals(MIME, ignoreCase = true) }
        }
    } catch (e: Exception) { false }

    /**
     * One video stream. Codec work happens on its own thread; the Flutter texture (SurfaceProducer) may only be
     * touched on the main thread, so those calls hop over and wait.
     */
    private class Decoder(private val producer: TextureRegistry.SurfaceProducer, private val main: Handler) {
        private val thread = HandlerThread("pcremote-video").apply { start() }
        private val handler = Handler(thread.looper)
        private var codec: MediaCodec? = null
        private var width = 0
        private var height = 0
        private var needKey = true
        private var surfaceGone = false
        private var pts = 0L
        private val info = MediaCodec.BufferInfo()

        init {
            producer.setCallback(object : TextureRegistry.SurfaceProducer.Callback {
                override fun onSurfaceAvailable() {
                    handler.post { surfaceGone = false; stopCodec(); needKey = true }
                }
                override fun onSurfaceCleanup() {
                    // The surface goes away when this returns: stop drawing into it first.
                    onCodecThread { surfaceGone = true; stopCodec() }
                }
            })
        }

        fun feed(data: ByteArray, w: Int, h: Int, key: Boolean, done: (Boolean) -> Unit) {
            handler.post {
                try {
                    if (surfaceGone) { done(true); return@post }
                    if (codec == null || w != width || h != height) {
                        if (!key) { needKey = true; done(false); return@post } // can only start on a full picture
                        start(w, h)
                    }
                    if (needKey && !key) { done(false); return@post }
                    needKey = false
                    val c = codec!!
                    val index = c.dequeueInputBuffer(50_000)
                    if (index < 0) { done(true); return@post } // decoder busy: drop this one, the next will do
                    val buf = c.getInputBuffer(index)!!
                    buf.clear()
                    buf.put(data)
                    pts += 33_333
                    c.queueInputBuffer(index, 0, data.size, pts, 0)
                    drain(c)
                    done(true)
                } catch (e: Exception) {
                    // Decoder error (bad packet, codec reset): start over from the next keyframe.
                    stopCodec()
                    needKey = true
                    done(false)
                }
            }
        }

        private fun drain(c: MediaCodec) {
            while (true) {
                val out = c.dequeueOutputBuffer(info, 0)
                if (out >= 0) c.releaseOutputBuffer(out, true) // show it now
                else if (out == MediaCodec.INFO_TRY_AGAIN_LATER) return
                // format / buffer changes: just keep going
            }
        }

        private fun start(w: Int, h: Int) {
            stopCodec()
            width = w; height = h
            var surface: android.view.Surface? = null
            onMain { producer.setSize(w, h); surface = producer.surface }
            val format = MediaFormat.createVideoFormat(MIME, w, h)
            if (Build.VERSION.SDK_INT >= 30) format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            format.setInteger(MediaFormat.KEY_PRIORITY, 0) // real time
            val c = MediaCodec.createDecoderByType(MIME)
            c.configure(format, surface ?: throw IllegalStateException("no surface"), null, 0)
            c.start()
            codec = c
        }

        private fun stopCodec() {
            codec?.let {
                try { it.stop() } catch (_: Exception) {}
                try { it.release() } catch (_: Exception) {}
            }
            codec = null
        }

        fun release() {
            handler.post {
                stopCodec()
                main.post { try { producer.release() } catch (_: Exception) {} }
                thread.quitSafely()
            }
        }

        /** Runs [block] on the main thread and waits for it (at most 2 s). */
        private fun onMain(block: () -> Unit) {
            if (Looper.myLooper() == Looper.getMainLooper()) { block(); return }
            val done = CountDownLatch(1)
            main.post { try { block() } finally { done.countDown() } }
            done.await(2, TimeUnit.SECONDS)
        }

        /** Runs [block] on the codec thread and waits for it (at most 2 s). */
        private fun onCodecThread(block: () -> Unit) {
            if (Looper.myLooper() == thread.looper) { block(); return }
            val done = CountDownLatch(1)
            if (!handler.post { try { block() } finally { done.countDown() } }) return
            done.await(2, TimeUnit.SECONDS)
        }
    }
}
