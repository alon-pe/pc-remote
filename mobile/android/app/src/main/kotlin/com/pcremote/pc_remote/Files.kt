package com.pcremote.pc_remote

import android.app.Activity
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.OpenableColumns
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.util.concurrent.Executors

/**
 * Channel "pcremote/files": files to and from the PC.
 *   pick()                     -> [{uri, name, size, mime}] chosen in Android's file picker (several allowed), [] if cancelled
 *   open(uri) -> id;  read(id, max) -> bytes (null at the end);  close(id)
 *   create(name, mime) -> id   a new file in Downloads/PcRemote (Android 10+: no storage permission needed)
 *   write(id, bytes);  finish(id) -> {uri, name};  abort(id)
 *   view(uri, mime)            opens a received file in another app
 * File work runs on a background thread; results come back on the main thread.
 */
class Files(private val activity: Activity) : MethodChannel.MethodCallHandler {
    companion object {
        const val CHANNEL = "pcremote/files"
        const val PICK_REQUEST = 4711

        /** Name, size and type of a content:// file (from a picker or another app's Share). */
        fun describe(context: Context, uri: Uri): Map<String, Any?> {
            var name: String? = null
            var size: Long = -1
            try {
                context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { c ->
                    if (c.moveToFirst()) {
                        val n = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val s = c.getColumnIndex(OpenableColumns.SIZE)
                        if (n >= 0) name = c.getString(n)
                        if (s >= 0 && !c.isNull(s)) size = c.getLong(s)
                    }
                }
            } catch (_: Exception) {}
            return mapOf(
                "uri" to uri.toString(),
                "name" to (name ?: uri.lastPathSegment ?: "file"),
                "size" to size,
                "mime" to context.contentResolver.getType(uri),
            )
        }
    }

    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val reads = HashMap<Int, InputStream>()
    private class Out(val stream: OutputStream, val uri: Uri?, val file: File?, val name: String)
    private val writes = HashMap<Int, Out>()
    private var nextId = 1
    private var pickResult: MethodChannel.Result? = null

    private fun bg(result: MethodChannel.Result, block: () -> Any?) {
        io.execute {
            try {
                val v = block()
                main.post { result.success(v) }
            } catch (e: Exception) {
                main.post { result.error("FILE_ERROR", e.message ?: e.javaClass.simpleName, null) }
            }
        }
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "pick" -> {
                pickResult?.success(emptyList<Any>())
                pickResult = result
                val i = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = "*/*"
                    putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
                }
                activity.startActivityForResult(i, PICK_REQUEST)
            }
            "open" -> {
                val uri = Uri.parse(call.argument<String>("uri"))
                bg(result) {
                    val s = activity.contentResolver.openInputStream(uri) ?: throw IllegalStateException("Can't read that file")
                    synchronized(reads) { val id = nextId++; reads[id] = s; id }
                }
            }
            "read" -> {
                val id = call.argument<Int>("id") ?: 0
                val max = call.argument<Int>("max") ?: 49152
                bg(result) {
                    val s = synchronized(reads) { reads[id] } ?: throw IllegalStateException("Not open")
                    val buf = ByteArray(max)
                    var n = 0
                    while (n < max) {
                        val r = s.read(buf, n, max - n)
                        if (r < 0) break
                        n += r
                    }
                    if (n == 0) null else buf.copyOf(n)
                }
            }
            "close" -> {
                val id = call.argument<Int>("id") ?: 0
                bg(result) { synchronized(reads) { reads.remove(id) }?.close(); null }
            }
            "create" -> {
                val name = call.argument<String>("name") ?: "file"
                val mime = call.argument<String>("mime") ?: "application/octet-stream"
                bg(result) { create(name, mime) }
            }
            "write" -> {
                val id = call.argument<Int>("id") ?: 0
                val data = call.argument<ByteArray>("data") ?: ByteArray(0)
                bg(result) { (synchronized(writes) { writes[id] } ?: throw IllegalStateException("Not open")).stream.write(data); null }
            }
            "finish" -> {
                val id = call.argument<Int>("id") ?: 0
                bg(result) {
                    val o = synchronized(writes) { writes.remove(id) } ?: throw IllegalStateException("Not open")
                    o.stream.close()
                    if (o.uri != null && Build.VERSION.SDK_INT >= 29) {
                        activity.contentResolver.update(o.uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null)
                    }
                    mapOf("uri" to (o.uri?.toString() ?: Uri.fromFile(o.file).toString()), "name" to o.name)
                }
            }
            "abort" -> {
                val id = call.argument<Int>("id") ?: 0
                bg(result) {
                    val o = synchronized(writes) { writes.remove(id) }
                    if (o != null) {
                        try { o.stream.close() } catch (_: Exception) {}
                        if (o.uri != null) activity.contentResolver.delete(o.uri, null, null)
                        o.file?.delete()
                    }
                    null
                }
            }
            "view" -> {
                val uri = Uri.parse(call.argument<String>("uri"))
                val mime = call.argument<String>("mime") ?: activity.contentResolver.getType(uri) ?: "*/*"
                try {
                    val i = Intent(Intent.ACTION_VIEW).apply {
                        setDataAndType(uri, mime)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                    activity.startActivity(Intent.createChooser(i, "Open with"))
                    result.success(true)
                } catch (e: Exception) {
                    result.success(false)
                }
            }
            else -> result.notImplemented()
        }
    }

    /** A new file in Downloads/PcRemote. */
    private fun create(name: String, mime: String): Int {
        val out: Out = if (Build.VERSION.SDK_INT >= 29) {
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, name)
                put(MediaStore.MediaColumns.MIME_TYPE, mime)
                put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/PcRemote")
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val uri = activity.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IllegalStateException("Couldn't create the file in Downloads")
            Out(activity.contentResolver.openOutputStream(uri) ?: throw IllegalStateException("Couldn't write the file"), uri, null, name)
        } else {
            // Older Android: the app's own Downloads folder (no storage permission needed).
            val dir = File(activity.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), "PcRemote").apply { mkdirs() }
            var f = File(dir, name)
            var n = 2
            while (f.exists()) { f = File(dir, "${name.substringBeforeLast('.')} ($n)${if (name.contains('.')) "." + name.substringAfterLast('.') else ""}"); n++ }
            Out(FileOutputStream(f), null, f, f.name)
        }
        return synchronized(writes) { val id = nextId++; writes[id] = out; id }
    }

    /** From MainActivity.onActivityResult. */
    fun onPicked(requestCode: Int, resultCode: Int, data: Intent?): Boolean {
        if (requestCode != PICK_REQUEST) return false
        val r = pickResult ?: return true
        pickResult = null
        if (resultCode != Activity.RESULT_OK || data == null) { r.success(emptyList<Any>()); return true }
        val uris = mutableListOf<Uri>()
        data.clipData?.let { c -> for (i in 0 until c.itemCount) uris.add(c.getItemAt(i).uri) }
        if (uris.isEmpty()) data.data?.let { uris.add(it) }
        r.success(uris.map { describe(activity, it) })
        return true
    }
}
