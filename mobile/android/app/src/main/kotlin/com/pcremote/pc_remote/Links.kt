package com.pcremote.pc_remote

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/**
 * Channel "pcremote/links":
 *   initial()            -> the pcremote:// link the app was opened with (once), or null
 *   initialShare()       -> what another app shared to PC Remote when it opened it (once): {text, files:[…]}, or null
 *   share(text, title)   -> Android's share sheet (WhatsApp, SMS, mail…) with that text
 * and calls on Dart, when something arrives while the app is running (onNewIntent):
 *   "open"(link)         a pcremote:// link
 *   "shared"({text, files})   photos, files or a link shared from another app (its Share menu › PC Remote)
 */
class Links(private val activity: Activity) : MethodChannel.MethodCallHandler {
    companion object {
        const val CHANNEL = "pcremote/links"

        fun linkOf(intent: Intent?): String? =
            if (intent?.action == Intent.ACTION_VIEW && intent.data?.scheme == "pcremote") intent.dataString else null

        @Suppress("DEPRECATION")
        fun sharedOf(activity: Activity, intent: Intent?): Map<String, Any?>? {
            if (intent == null || (intent.action != Intent.ACTION_SEND && intent.action != Intent.ACTION_SEND_MULTIPLE)) return null
            val uris = mutableListOf<Uri>()
            if (intent.action == Intent.ACTION_SEND) {
                val u: Uri? = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                              else intent.getParcelableExtra(Intent.EXTRA_STREAM)
                if (u != null) uris.add(u)
            } else {
                val list: ArrayList<Uri>? = if (Build.VERSION.SDK_INT >= 33) intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
                                            else intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
                if (list != null) uris.addAll(list)
            }
            val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
            if (uris.isEmpty() && text.isNullOrBlank()) return null
            return mapOf("text" to text, "files" to uris.map { Files.describe(activity, it) })
        }
    }

    var channel: MethodChannel? = null
    private var initialUsed = false
    private var initialShareUsed = false

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "initial" -> {
                val link = if (initialUsed) null else linkOf(activity.intent)
                initialUsed = true
                result.success(link)
            }
            "initialShare" -> {
                val shared = if (initialShareUsed) null else sharedOf(activity, activity.intent)
                initialShareUsed = true
                result.success(shared)
            }
            "share" -> {
                val text = call.argument<String>("text") ?: return result.error("BAD_ARGS", "Missing text", null)
                val send = Intent(Intent.ACTION_SEND).apply {
                    type = "text/plain"
                    putExtra(Intent.EXTRA_TEXT, text)
                }
                activity.startActivity(Intent.createChooser(send, call.argument<String>("title") ?: "Share"))
                result.success(null)
            }
            else -> result.notImplemented()
        }
    }

    fun onNewIntent(intent: Intent) {
        initialUsed = true
        initialShareUsed = true
        linkOf(intent)?.let { channel?.invokeMethod("open", it) }
        sharedOf(activity, intent)?.let { channel?.invokeMethod("shared", it) }
    }
}
