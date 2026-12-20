package com.pcremote.pc_remote

import android.app.Activity
import android.content.ContentProvider
import android.content.ContentValues
import android.content.Intent
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.ParcelFileDescriptor
import android.provider.OpenableColumns
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.io.File

/**
 * Share the app: this phone hands out its own installed copy of PC Remote (Android keeps the APK it was installed
 * from, readable by the app itself).
 *
 * Channel "pcremote/app":
 *   apk()   -> {path, size, version}: the installed APK (the Dart side serves it on Wi-Fi for the QR code)
 *   send()  -> Android's share sheet with the APK (Quick Share, WhatsApp, mail…)
 *
 * Updates (update_check.dart downloads the new APK from the GitHub release and checks its checksum):
 *   updatePath() -> where to save it (this app's cache folder)
 *   install()    -> Android's "update this app?" screen; "settings" if Android first needs the
 *                   "install unknown apps" permission for PC Remote (its settings page opens)
 */
class AppShare(private val activity: Activity) : MethodChannel.MethodCallHandler {
    companion object {
        const val CHANNEL = "pcremote/app"
        const val MIME = "application/vnd.android.package-archive"
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "apk" -> {
                val f = File(activity.applicationInfo.sourceDir)
                result.success(mapOf("path" to f.path, "size" to f.length(), "version" to versionName(activity)))
            }
            "send" -> try {
                val uri = Uri.parse("content://${activity.packageName}.apk/${ApkProvider.fileName(activity)}")
                val send = Intent(Intent.ACTION_SEND).apply {
                    type = MIME
                    putExtra(Intent.EXTRA_STREAM, uri)
                    addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                }
                activity.startActivity(Intent.createChooser(send, "Send PC Remote").addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
                result.success(true)
            } catch (e: Exception) {
                result.error("send", e.message, null)
            }
            "updatePath" -> result.success(ApkProvider.updateFile(activity).also { it.parentFile?.mkdirs() }.path)
            "install" -> try {
                if (android.os.Build.VERSION.SDK_INT >= 26 && !activity.packageManager.canRequestPackageInstalls()) {
                    activity.startActivity(Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:${activity.packageName}")))
                    result.success("settings")
                } else {
                    val uri = Uri.parse("content://${activity.packageName}.apk/${ApkProvider.UPDATE}")
                    activity.startActivity(Intent(Intent.ACTION_VIEW).apply {
                        setDataAndType(uri, MIME)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    })
                    result.success("started")
                }
            } catch (e: Exception) {
                result.error("install", e.message, null)
            }
            else -> result.notImplemented()
        }
    }
}

fun versionName(a: android.content.Context): String = try {
    a.packageManager.getPackageInfo(a.packageName, 0).versionName ?: ""
} catch (_: Exception) { "" }

/**
 * Serves two files, read-only: this app's installed APK, as PcRemote-<version>.apk (Share the app), and a downloaded
 * update (update.apk in the cache folder, for Android's installer). Not exported; other apps get a file only through
 * a one-time permission.
 */
class ApkProvider : ContentProvider() {
    companion object {
        const val UPDATE = "update.apk"
        fun fileName(c: android.content.Context) = "PcRemote-${versionName(c).ifEmpty { "app" }}.apk"
        fun updateFile(c: android.content.Context) = File(File(c.cacheDir, "update"), UPDATE)
    }

    private fun isUpdate(uri: Uri) = uri.lastPathSegment == UPDATE
    private fun apk(uri: Uri) = if (isUpdate(uri)) updateFile(context!!) else File(context!!.applicationInfo.sourceDir)

    override fun onCreate() = true

    override fun getType(uri: Uri) = AppShare.MIME

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        if (mode != "r") throw SecurityException("read only")
        return ParcelFileDescriptor.open(apk(uri), ParcelFileDescriptor.MODE_READ_ONLY)
    }

    override fun query(uri: Uri, projection: Array<out String>?, selection: String?, selectionArgs: Array<out String>?, sortOrder: String?): Cursor {
        val cols = projection ?: arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)
        val row = cols.map {
            when (it) {
                OpenableColumns.DISPLAY_NAME -> if (isUpdate(uri)) UPDATE else fileName(context!!)
                OpenableColumns.SIZE -> apk(uri).length()
                else -> null
            }
        }
        return MatrixCursor(cols).apply { addRow(row) }
    }

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null
    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?) = 0
    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?) = 0
}
