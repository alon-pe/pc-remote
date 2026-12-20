package com.pcremote.pc_remote

import android.content.Intent
import io.flutter.embedding.android.FlutterFragmentActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodChannel

// A FragmentActivity so BiometricPrompt can show (fingerprint unlock).
class MainActivity : FlutterFragmentActivity() {
    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        // Android's id for this app on this phone: stays the same after a reinstall (the phone's id for PCs).
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, "pcremote/device").setMethodCallHandler { call, result ->
            when (call.method) {
                "androidId" -> result.success(try { android.provider.Settings.Secure.getString(contentResolver, android.provider.Settings.Secure.ANDROID_ID) } catch (_: Exception) { null })
                // When the clipboard last changed (ms), without reading it: the app reads it only for a new copy,
                // so Android's "PC Remote pasted from your clipboard" note doesn't show every time it's opened.
                "clipStamp" -> result.success(try {
                    val d = (getSystemService(CLIPBOARD_SERVICE) as android.content.ClipboardManager).primaryClipDescription
                    when {
                        d == null -> null
                        !d.hasMimeType(android.content.ClipDescription.MIMETYPE_TEXT_PLAIN) && !d.hasMimeType(android.content.ClipDescription.MIMETYPE_TEXT_HTML) -> null
                        android.os.Build.VERSION.SDK_INT >= 26 -> d.timestamp
                        else -> 0L
                    }
                } catch (_: Exception) { null })
                else -> result.notImplemented()
            }
        }
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, BiometricKeys.CHANNEL)
            .setMethodCallHandler(BiometricKeys(this))
        files = Files(this).also {
            MethodChannel(flutterEngine.dartExecutor.binaryMessenger, Files.CHANNEL).setMethodCallHandler(it)
        }
        links = Links(this).also {
            it.channel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, Links.CHANNEL).apply { setMethodCallHandler(it) }
        }
        share = ScreenShare(this).also {
            MethodChannel(flutterEngine.dartExecutor.binaryMessenger, ScreenShare.CHANNEL).setMethodCallHandler(it)
            io.flutter.plugin.common.EventChannel(flutterEngine.dartExecutor.binaryMessenger, ScreenShare.EVENTS).setStreamHandler(it)
        }
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, Control.CHANNEL).setMethodCallHandler(Control(this))
        MethodChannel(flutterEngine.dartExecutor.binaryMessenger, AppShare.CHANNEL).setMethodCallHandler(AppShare(this))
        video = VideoDecoders(flutterEngine.renderer).also {
            MethodChannel(flutterEngine.dartExecutor.binaryMessenger, VideoDecoders.CHANNEL).setMethodCallHandler(it)
        }
    }

    private var video: VideoDecoders? = null
    private var share: ScreenShare? = null
    private var links: Links? = null
    private var files: Files? = null

    @Deprecated("Android's file picker answers here")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (files?.onPicked(requestCode, resultCode, data) == true) return
        if (share?.onActivityResult(requestCode, resultCode, data) == true) return
        @Suppress("DEPRECATION")
        super.onActivityResult(requestCode, resultCode, data)
    }

    // singleTop: a link tapped while the app runs arrives here.
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        links?.onNewIntent(intent)
    }

    override fun cleanUpFlutterEngine(flutterEngine: FlutterEngine) {
        stopService(Intent(this, ShareService::class.java)) // the app is going away: stop sharing the screen
        video?.releaseAll()
        video = null
        super.cleanUpFlutterEngine(flutterEngine)
    }
}
