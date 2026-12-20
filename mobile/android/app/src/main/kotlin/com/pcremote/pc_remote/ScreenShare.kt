package com.pcremote.pc_remote

import android.Manifest
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.util.DisplayMetrics
import android.view.WindowManager
import io.flutter.plugin.common.EventChannel
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/**
 * Sharing this phone's screen with a PC (View phone on the PC). Android asks the person every time
 * ("Start recording or casting?"); while sharing, a notification with Stop shows, and Android shows its own
 * casting sign. The screen is encoded as H.264 by the phone's hardware encoder; each access unit goes to Dart
 * (EventChannel), which sends it to the PC.
 *
 * Methods: start {maxSide, bitrate, fps} → {w, h} or null (declined), stop, key (ask for a full picture now),
 * pause {on}. Events: {key: bool, data: bytes, w, h} per access unit; {stopped: true, by: "user"} for the
 * notification's Stop, {stopped: true, by: "android"} when Android ends the capture (an app shared alone closed,
 * the status bar's stop, an encoder error).
 */
class ScreenShare(private val activity: Activity) : MethodChannel.MethodCallHandler, EventChannel.StreamHandler {
    companion object {
        const val CHANNEL = "pcremote/share"
        const val EVENTS = "pcremote/share/frames"
        const val REQUEST = 7301
        private val main = Handler(Looper.getMainLooper())

        /** The one running share (the service owns it); null when not sharing. */
        @Volatile var running: Encoder? = null
        var sink: EventChannel.EventSink? = null
        /** Waiting for the service to start capturing: answers start's result. */
        var pendingStart: MethodChannel.Result? = null
        var wanted = Triple(1600, 3_000_000, 30)
        /** Keep the screen on while sharing (sharing with another phone: a screen that sleeps shows nothing). */
        @Volatile var keepScreenOn = false

        fun emit(event: Map<String, Any>) = main.post { sink?.success(event) }

        fun answerStart(value: Any?) = main.post {
            pendingStart?.success(value)
            pendingStart = null
        }
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "start" -> {
                if (running != null || pendingStart != null) return result.error("busy", "Already sharing", null)
                wanted = Triple(call.argument<Int>("maxSide") ?: 1600, call.argument<Int>("bitrate") ?: 3_000_000, call.argument<Int>("fps") ?: 30)
                keepScreenOn = call.argument<Boolean>("keepScreenOn") == true
                if (Build.VERSION.SDK_INT >= 33 &&
                    activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                    activity.requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQUEST + 1) // the Stop notification
                }
                pendingStart = result
                val mpm = activity.getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                @Suppress("DEPRECATION")
                // entire: only offer the entire screen (Android 14+; older ones only have that anyway).
                val intent = if (call.argument<Boolean>("entire") == true && Build.VERSION.SDK_INT >= 34)
                    mpm.createScreenCaptureIntent(android.media.projection.MediaProjectionConfig.createConfigForDefaultDisplay())
                else mpm.createScreenCaptureIntent()
                activity.startActivityForResult(intent, REQUEST)
            }
            "stop" -> {
                // Let go of the capture right away, so a new start (Change what's shared) isn't "busy".
                running?.release()
                running = null
                activity.stopService(Intent(activity, ShareService::class.java))
                result.success(null)
            }
            "key" -> {
                running?.requestKeyframe()
                result.success(null)
            }
            "bitrate" -> {
                running?.setBitrate(call.argument<Int>("bps") ?: 0)
                result.success(null)
            }
            "pause" -> {
                running?.pause(call.argument<Boolean>("on") == true)
                result.success(null)
            }
            else -> result.notImplemented()
        }
    }

    /** Android's answer to "Start recording or casting?". */
    fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?): Boolean {
        if (requestCode != REQUEST) return false
        if (resultCode != Activity.RESULT_OK || data == null) {
            answerStart(null)
            return true
        }
        // Android 10+: capturing needs a foreground service of the "media projection" type, started first.
        val i = Intent(activity, ShareService::class.java).putExtra("code", resultCode).putExtra("data", data)
        if (Build.VERSION.SDK_INT >= 26) activity.startForegroundService(i) else activity.startService(i)
        return true
    }

    override fun onListen(arguments: Any?, events: EventChannel.EventSink?) { sink = events }
    override fun onCancel(arguments: Any?) { sink = null }

    /**
     * Screen → virtual display → encoder surface → access units. When the phone turns, the encoder is made again at
     * the new size and the same virtual display is resized onto it (Android 14+ allows one virtual display per
     * projection). Pausing takes the display's surface away, so nothing is captured.
     */
    class Encoder(private val projection: MediaProjection, private val context: Context, private val maxSide: Int,
                  bitrate: Int, private val fps: Int) {
        /** The bitrate now: lowered when the link can't keep up (camera pictures are big), raised when it can. */
        @Volatile private var bitrate = bitrate

        fun setBitrate(bps: Int) {
            if (bps < 200_000) return
            val b = try { caps?.bitrateRange?.clamp(bps) ?: bps } catch (_: Exception) { bps }
            bitrate = b
            handler.post {
                try { codec?.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, b) }) } catch (_: Exception) {}
            }
        }

        private val thread = HandlerThread("ScreenShare").apply { start() }
        private val handler = Handler(thread.looper)
        private val displays = context.getSystemService(Context.DISPLAY_SERVICE) as DisplayManager
        private var codec: MediaCodec? = null
        private var surface: android.view.Surface? = null
        private var display: VirtualDisplay? = null
        private var paused = false
        private val dpi = context.resources.displayMetrics.densityDpi
        /** What this phone's H.264 encoder takes (sizes, bitrates); asked once. (Declared before init, which uses it.) */
        private val caps: MediaCodecInfo.VideoCapabilities? by lazy { askCaps() }
        @Volatile var width = 0
        @Volatile var height = 0

        private val turned = object : DisplayManager.DisplayListener {
            override fun onDisplayAdded(id: Int) {}
            override fun onDisplayRemoved(id: Int) {}
            override fun onDisplayChanged(id: Int) { if (id == android.view.Display.DEFAULT_DISPLAY) checkSize() }
        }

        init {
            try {
                val (w, h) = fit()
                startCodec(w, h)
                // Android 14+: a callback must be registered before the virtual display is made.
                projection.registerCallback(object : MediaProjection.Callback() {
                    override fun onStop() { emit(mapOf("stopped" to true, "by" to "android")) }
                }, handler)
                display = projection.createVirtualDisplay("PC Remote", w, h, dpi,
                    DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface, null, handler)
                displays.registerDisplayListener(turned, handler)
            } catch (e: Exception) {
                // Free what started, but keep the capture: the caller may try a smaller size with it.
                try { display?.release() } catch (_: Exception) {}
                try { codec?.release() } catch (_: Exception) {}
                try { surface?.release() } catch (_: Exception) {}
                thread.quitSafely()
                throw e
            }
        }

        /**
         * The screen's size now (it changes when the phone turns), scaled to [maxSide], in steps of 16, and smaller
         * still until this phone's encoder takes it (many only go up to about 1088 tall: they're made for landscape
         * video, and a phone held upright is tall).
         */
        private fun fit(): Pair<Int, Int> {
            val m = DisplayMetrics()
            @Suppress("DEPRECATION") displays.getDisplay(android.view.Display.DEFAULT_DISPLAY).getRealMetrics(m)
            var scale = minOf(1.0, maxSide.toDouble() / maxOf(m.widthPixels, m.heightPixels))
            val caps = videoCaps()
            while (true) {
                val w = maxOf(16, (m.widthPixels * scale).toInt() / 16 * 16)
                val h = maxOf(16, (m.heightPixels * scale).toInt() / 16 * 16)
                if (caps == null || maxOf(w, h) <= 320) return w to h
                val ok = try { caps.isSizeSupported(w, h) } catch (_: Exception) { true }
                if (ok) return w to h
                scale *= 0.9
            }
        }

        private fun videoCaps() = caps

        private fun askCaps(): MediaCodecInfo.VideoCapabilities? = try {
            val c = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            try { c.codecInfo.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC).videoCapabilities } finally { c.release() }
        } catch (_: Exception) { null }

        private fun startCodec(w: Int, h: Int) {
            try {
                startCodec(w, h, plain = false)
            } catch (e: Exception) {
                // Some encoders refuse the extras (low latency, repeating a still picture): try without them.
                // (A failed try released its own codec; [codec] is still the one in use, if any.)
                startCodec(w, h, plain = true)
            }
        }

        private fun startCodec(w: Int, h: Int, plain: Boolean) {
            width = w
            height = h
            val rate = try { videoCaps()?.bitrateRange?.clamp(bitrate) ?: bitrate } catch (_: Exception) { bitrate }
            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, rate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2) // a lost picture heals within 2 s
                if (!plain) {
                    setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 500_000L) // a still screen still sends now and then
                    if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
            }
            val c = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            var config: ByteArray? = null // SPS/PPS, put in front of every full picture
            c.setCallback(object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(mc: MediaCodec, index: Int) {}
                override fun onOutputFormatChanged(mc: MediaCodec, format: MediaFormat) {}
                override fun onError(mc: MediaCodec, e: MediaCodec.CodecException) {
                    if (mc === codec) emit(mapOf("stopped" to true, "by" to "android", "error" to (e.message ?: "encoder error")))
                }
                override fun onOutputBufferAvailable(mc: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                    try {
                        if (mc !== codec) return
                        val buf = mc.getOutputBuffer(index) ?: return
                        val bytes = ByteArray(info.size)
                        buf.position(info.offset)
                        buf.get(bytes, 0, info.size)
                        if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                            config = bytes
                        } else if (info.size > 0) {
                            val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                            val au = if (key && config != null) config!! + bytes else bytes
                            emit(mapOf("key" to key, "data" to au, "w" to w, "h" to h))
                        }
                    } catch (_: Exception) {
                    } finally {
                        try { mc.releaseOutputBuffer(index, false) } catch (_: Exception) {}
                    }
                }
            }, handler)
            try {
                c.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                surface = c.createInputSurface()
                c.start()
            } catch (e: Exception) {
                try { c.release() } catch (_: Exception) {}
                throw e
            }
            codec = c
        }

        /** On the capture thread: the phone turned, so start a new encoder at the new size. */
        private fun checkSize() {
            val (w, h) = fit()
            if (w == width && h == height) return
            val oldCodec = codec
            val oldSurface = surface
            try {
                startCodec(w, h)
                display?.resize(w, h, dpi)
                display?.surface = if (paused) null else surface
            } catch (_: Exception) {}
            try { oldCodec?.stop() } catch (_: Exception) {}
            try { oldCodec?.release() } catch (_: Exception) {}
            try { oldSurface?.release() } catch (_: Exception) {}
        }

        fun pause(on: Boolean) = handler.post {
            paused = on
            display?.surface = if (on) null else surface
            if (!on) requestKeyframe()
        }

        fun requestKeyframe() {
            try { codec?.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }) } catch (_: Exception) {}
        }

        fun release() {
            try { displays.unregisterDisplayListener(turned) } catch (_: Exception) {}
            try { display?.release() } catch (_: Exception) {}
            display = null
            try { codec?.stop() } catch (_: Exception) {}
            try { codec?.release() } catch (_: Exception) {}
            codec = null
            try { surface?.release() } catch (_: Exception) {}
            try { projection.stop() } catch (_: Exception) {}
            thread.quitSafely()
        }
    }
}

/** Keeps the share running (Android requires a foreground service) and shows the notification with Stop. */
class ShareService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == "stop") {
            ScreenShare.emit(mapOf("stopped" to true, "by" to "user")) // the notification's Stop: end it all
            stopSelf()
            return START_NOT_STICKY
        }
        val code = intent?.getIntExtra("code", 0) ?: 0
        @Suppress("DEPRECATION")
        val data: Intent? = if (Build.VERSION.SDK_INT >= 33) intent?.getParcelableExtra("data", Intent::class.java) else intent?.getParcelableExtra("data")
        if (data == null) {
            ScreenShare.answerStart(null)
            stopSelf()
            return START_NOT_STICKY
        }
        val n = notification()
        if (Build.VERSION.SDK_INT >= 29) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION) else startForeground(1, n)
        try {
            val mpm = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            val projection = mpm.getMediaProjection(code, data) ?: throw IllegalStateException("Android gave no capture")
            val (maxSide, bitrate, fps) = ScreenShare.wanted
            // Some phones' video encoders refuse a large size: try smaller ones before giving up.
            var enc: ScreenShare.Encoder? = null
            var first: Exception? = null
            for ((side, rate) in listOf(maxSide to bitrate, 1280 to minOf(bitrate, 4_000_000), 960 to minOf(bitrate, 2_000_000))) {
                if (side > maxSide) continue
                try {
                    enc = ScreenShare.Encoder(projection, this, side, rate, fps)
                    break
                } catch (e: Exception) {
                    if (first == null) first = e
                }
            }
            if (enc == null) {
                projection.stop()
                throw first ?: IllegalStateException("the video encoder didn't start")
            }
            ScreenShare.running = enc
            if (ScreenShare.keepScreenOn) holdScreen()
            ScreenShare.answerStart(mapOf("w" to enc.width, "h" to enc.height))
        } catch (e: Exception) {
            // Not "you didn't allow": say what went wrong.
            val at = e.stackTrace.firstOrNull { it.className.startsWith("android.media") || it.className.startsWith("com.pcremote") }
                ?: e.stackTrace.firstOrNull()
            val where = if (at != null) " at ${at.className.substringAfterLast('.')}.${at.methodName}" else ""
            ScreenShare.answerStart(mapOf("error" to "${e.javaClass.simpleName}${e.message?.let { ": $it" } ?: ""}$where (${android.os.Build.MODEL}, Android ${android.os.Build.VERSION.RELEASE})"))
            stopSelf()
        }
        return START_NOT_STICKY
    }

    // The app was swiped away: stop sharing with it (the manifest also says stopWithTask).
    override fun onTaskRemoved(rootIntent: Intent?) {
        stopSelf()
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        letScreenSleep()
        ScreenShare.running?.release()
        ScreenShare.running = null
        super.onDestroy()
    }

    // Keeps the screen on while this service shares (whatever app is in front), and only then: it goes with the
    // service when sharing stops. Android's own sleep timer counts again after that.
    private var screenLock: android.os.PowerManager.WakeLock? = null

    private fun holdScreen() {
        if (screenLock != null) return
        try {
            val pm = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
            @Suppress("DEPRECATION")
            screenLock = pm.newWakeLock(android.os.PowerManager.SCREEN_BRIGHT_WAKE_LOCK, "PcRemote:sharing").apply {
                setReferenceCounted(false)
                acquire(4 * 60 * 60 * 1000L) // a safety limit: 4 hours
            }
        } catch (_: Exception) {}
    }

    private fun letScreenSleep() {
        try { screenLock?.let { if (it.isHeld) it.release() } } catch (_: Exception) {}
        screenLock = null
    }

    private fun notification(): Notification {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= 26) {
            nm.createNotificationChannel(NotificationChannel("share", "Sharing the screen", NotificationManager.IMPORTANCE_LOW))
        }
        val stop = PendingIntent.getService(this, 0, Intent(this, ShareService::class.java).setAction("stop"),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val open = PendingIntent.getActivity(this, 1, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE)
        @Suppress("DEPRECATION")
        val b = if (Build.VERSION.SDK_INT >= 26) Notification.Builder(this, "share") else Notification.Builder(this)
        return b.setSmallIcon(android.R.drawable.ic_menu_view)
            .setContentTitle("Sharing your screen with a PC")
            .setContentText("The PC can see everything on this screen. Tap Stop to end it.")
            .setOngoing(true)
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, "Stop", stop).build())
            .build()
    }
}
