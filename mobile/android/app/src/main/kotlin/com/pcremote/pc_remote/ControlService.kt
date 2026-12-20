package com.pcremote.pc_remote

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Path
import android.hardware.display.DisplayManager
import android.provider.Settings
import android.util.DisplayMetrics
import android.view.Display
import android.view.accessibility.AccessibilityEvent
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel

/**
 * Control from a PC (View phone, step 2): Android lets an app tap and swipe in other apps only through an
 * accessibility service the person turns on in Settings › Accessibility. This one only performs gestures and
 * Back / Home / Recent apps / notifications; it doesn't read windows' content. Dart sends it what the PC asked for,
 * and only while this phone shares its screen with that PC (see share_screen.dart).
 */
class ControlService : AccessibilityService() {
    companion object {
        @Volatile var instance: ControlService? = null
    }

    override fun onServiceConnected() {
        instance = this
    }

    override fun onUnbind(intent: Intent?): Boolean {
        instance = null
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        instance = null
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {}
    override fun onInterrupt() {}

    /** The screen's size in pixels now (it changes when the phone turns). */
    private fun screen(): Pair<Int, Int> {
        val m = DisplayMetrics()
        val dm = getSystemService(Context.DISPLAY_SERVICE) as DisplayManager
        @Suppress("DEPRECATION") dm.getDisplay(Display.DEFAULT_DISPLAY).getRealMetrics(m)
        return m.widthPixels to m.heightPixels
    }

    /** Points 0..1 across the screen → one finger moving through them in [ms]. One point = a tap or a press. */
    fun gesture(points: List<Pair<Double, Double>>, ms: Long): Boolean {
        if (points.isEmpty()) return false
        val (w, h) = screen()
        fun px(v: Double, size: Int) = (v.coerceIn(0.0, 1.0) * (size - 1)).toFloat()
        val path = Path()
        path.moveTo(px(points[0].first, w), px(points[0].second, h))
        for (p in points.drop(1)) path.lineTo(px(p.first, w), px(p.second, h))
        val stroke = GestureDescription.StrokeDescription(path, 0, ms.coerceIn(1, 10_000))
        return dispatchGesture(GestureDescription.Builder().addStroke(stroke).build(), null, null)
    }

    fun global(action: String): Boolean = performGlobalAction(when (action) {
        "back" -> GLOBAL_ACTION_BACK
        "home" -> GLOBAL_ACTION_HOME
        "recents" -> GLOBAL_ACTION_RECENTS
        "notifications" -> GLOBAL_ACTION_NOTIFICATIONS
        else -> return false
    })
}

/** Channel "pcremote/control": enabled, openSettings, gesture {pts: [x, y, x, y…], ms}, global {a}. */
class Control(private val activity: Activity) : MethodChannel.MethodCallHandler {
    companion object { const val CHANNEL = "pcremote/control" }

    /** Is this app's service on in Settings › Accessibility (and running)? */
    private fun enabled(): Boolean {
        if (ControlService.instance != null) return true
        val on = Settings.Secure.getString(activity.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: return false
        val me = ComponentName(activity, ControlService::class.java)
        return on.split(':').any { ComponentName.unflattenFromString(it) == me }
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "enabled" -> result.success(enabled() && ControlService.instance != null)
            "openSettings" -> {
                try {
                    activity.startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    result.success(true)
                } catch (_: Exception) { result.success(false) }
            }
            "appInfo" -> {
                // Android 13+ greys out the switch for apps installed from a file until "Allow restricted settings"
                // (App info › ⋮) is chosen.
                try {
                    activity.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, android.net.Uri.fromParts("package", activity.packageName, null))
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    result.success(true)
                } catch (_: Exception) { result.success(false) }
            }
            "gesture" -> {
                val s = ControlService.instance ?: return result.success(false)
                val flat = (call.argument<List<Number>>("pts") ?: emptyList()).map { it.toDouble() }
                val pts = (0 until flat.size / 2).map { flat[it * 2] to flat[it * 2 + 1] }
                result.success(s.gesture(pts, (call.argument<Number>("ms") ?: 60).toLong()))
            }
            "global" -> {
                val s = ControlService.instance ?: return result.success(false)
                result.success(s.global(call.argument<String>("a") ?: ""))
            }
            else -> result.notImplemented()
        }
    }
}
