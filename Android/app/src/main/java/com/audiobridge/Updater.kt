package com.audiobridge

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import androidx.core.content.FileProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL

/**
 * "Check for updates": asks GitHub for the latest release, downloads its AudioBridge.apk and
 * hands it to Android's package installer, which asks the user to confirm. Android only accepts
 * it when it is signed with the same key as the installed app.
 *
 * A copy installed from Google Play is never updated this way (Play policy): it opens the
 * Play listing instead.
 */
object Updater {
    const val RELEASES_PAGE = "https://github.com/Stastyle/AudioBridge/releases/latest"
    private const val LATEST_API = "https://api.github.com/repos/Stastyle/AudioBridge/releases/latest"
    private const val ASSET_NAME = "AudioBridge.apk"
    private const val PLAY_PACKAGE = "com.android.vending"

    data class Release(val version: String, val apkUrl: String?)

    fun currentVersion(context: Context): String =
        context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "0"

    fun installedFromPlay(context: Context): Boolean = runCatching {
        val pm = context.packageManager
        val installer = if (Build.VERSION.SDK_INT >= 30) {
            pm.getInstallSourceInfo(context.packageName).installingPackageName
        } else {
            @Suppress("DEPRECATION") pm.getInstallerPackageName(context.packageName)
        }
        installer == PLAY_PACKAGE
    }.getOrDefault(false)

    fun playListingIntent(context: Context): Intent =
        Intent(Intent.ACTION_VIEW, Uri.parse("market://details?id=${context.packageName}"))

    suspend fun fetchLatest(): Release = withContext(Dispatchers.IO) {
        val conn = open(LATEST_API).apply { setRequestProperty("Accept", "application/vnd.github+json") }
        try {
            if (conn.responseCode != 200) throw IllegalStateException("GitHub answered ${conn.responseCode}")
            val json = JSONObject(conn.inputStream.bufferedReader().use { it.readText() })
            val tag = json.getString("tag_name").trimStart('v', 'V')
            val assets = json.optJSONArray("assets")
            var url: String? = null
            if (assets != null) for (i in 0 until assets.length()) {
                val a = assets.getJSONObject(i)
                if (a.optString("name").equals(ASSET_NAME, ignoreCase = true)) {
                    url = a.getString("browser_download_url")
                    break
                }
            }
            Release(tag, url)
        } finally {
            conn.disconnect()
        }
    }

    /** True when [latest] is a higher version than [current] ("1.2.0" > "1.1.1"). */
    fun isNewer(latest: String, current: String): Boolean {
        fun parts(v: String) = v.split('.', '-').map { it.toIntOrNull() ?: 0 }
        val a = parts(latest)
        val b = parts(current)
        for (i in 0 until maxOf(a.size, b.size)) {
            val x = a.getOrElse(i) { 0 }
            val y = b.getOrElse(i) { 0 }
            if (x != y) return x > y
        }
        return false
    }

    /** Downloads the APK into the app's cache and returns the installer intent for it. */
    suspend fun download(context: Context, release: Release): Intent = withContext(Dispatchers.IO) {
        val url = release.apkUrl ?: throw IllegalStateException("This release has no Android download.")
        val dir = File(context.cacheDir, "updates").apply { mkdirs() }
        dir.listFiles()?.forEach { it.delete() }
        val file = File(dir, ASSET_NAME)
        val conn = open(url) // GitHub redirects to its file host; HttpURLConnection follows https→https.
        try {
            if (conn.responseCode != 200) throw IllegalStateException("Download failed (${conn.responseCode})")
            conn.inputStream.use { input -> file.outputStream().use { input.copyTo(it) } }
        } finally {
            conn.disconnect()
        }
        if (file.length() < 100_000) throw IllegalStateException("The downloaded file is too small to be an app.")

        val uri = FileProvider.getUriForFile(context, "${context.packageName}.updates", file)
        Intent(Intent.ACTION_VIEW)
            .setDataAndType(uri, "application/vnd.android.package-archive")
            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
    }

    private fun open(url: String): HttpURLConnection =
        (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 15_000
            readTimeout = 60_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "AudioBridge-Updater")
        }
}
