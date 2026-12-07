package com.papertodo.mobile;

import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import android.util.Base64;
import android.webkit.JavascriptInterface;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Native bridge exposed to WebView as {@code window.PaperTodoNative}.
 * Provides hardware-accelerated AES-256-GCM E2EE, clipboard access, system bar theming,
 * and SHA-256 verified in-app self-updates from GitHub Releases.
 */
public final class PaperTodoBridge {
    private static final SecureRandom RNG = new SecureRandom();
    private static final String[] CHINA_MIRROR_PREFIXES = new String[]{
            "https://gh-proxy.com/",
            "https://ghfast.top/"
    };

    private final MainActivity activity;
    private volatile File pendingInstallApk;

    public PaperTodoBridge(MainActivity activity) {
        this.activity = activity;
    }

    public void onActivityResumed() {
        File pending = pendingInstallApk;
        if (pending != null && pending.isFile()) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O || activity.getPackageManager().canRequestPackageInstalls()) {
                pendingInstallApk = null;
                launchApkInstaller(pending);
            }
        }
    }

    @JavascriptInterface
    public String getAppVersion() {
        try {
            PackageInfo info = activity.getPackageManager().getPackageInfo(activity.getPackageName(), 0);
            return info.versionName != null ? info.versionName : "1.0.0";
        } catch (Exception e) {
            return "1.0.0";
        }
    }

    @JavascriptInterface
    public String sha256Hex(String text) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] digest = md.digest((text != null ? text : "").getBytes(StandardCharsets.UTF_8));
            return toHex(digest);
        } catch (Exception e) {
            return "";
        }
    }

    @JavascriptInterface
    public String aesGcmEncrypt(String keyB64, String plaintextUtf8) {
        try {
            byte[] key = Base64.decode(keyB64, Base64.DEFAULT);
            byte[] iv = new byte[12];
            RNG.nextBytes(iv);
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, iv));
            byte[] ct = cipher.doFinal((plaintextUtf8 != null ? plaintextUtf8 : "").getBytes(StandardCharsets.UTF_8));
            JSONObject obj = new JSONObject();
            obj.put("v", 1);
            obj.put("iv", Base64.encodeToString(iv, Base64.NO_WRAP));
            obj.put("ct", Base64.encodeToString(ct, Base64.NO_WRAP));
            return obj.toString();
        } catch (Exception e) {
            return "";
        }
    }

    @JavascriptInterface
    public String aesGcmDecrypt(String keyB64, String ivB64, String ctB64) {
        try {
            byte[] key = Base64.decode(keyB64, Base64.DEFAULT);
            byte[] iv = Base64.decode(ivB64, Base64.DEFAULT);
            byte[] ct = Base64.decode(ctB64, Base64.DEFAULT);
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, iv));
            byte[] plain = cipher.doFinal(ct);
            return new String(plain, StandardCharsets.UTF_8);
        } catch (Exception e) {
            return null;
        }
    }

    @JavascriptInterface
    public void copyText(String text) {
        activity.runOnUiThread(() -> {
            try {
                ClipboardManager cm = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
                if (cm != null) {
                    cm.setPrimaryClip(ClipData.newPlainText("PaperTodo", text != null ? text : ""));
                }
            } catch (Exception ignored) {
            }
        });
    }

    @JavascriptInterface
    public String readClipboard() {
        final String[] holder = new String[]{""};
        final Object latch = new Object();
        activity.runOnUiThread(() -> {
            try {
                ClipboardManager cm = (ClipboardManager) activity.getSystemService(Context.CLIPBOARD_SERVICE);
                if (cm != null && cm.hasPrimaryClip()) {
                    ClipData clip = cm.getPrimaryClip();
                    if (clip != null && clip.getItemCount() > 0) {
                        CharSequence cs = clip.getItemAt(0).coerceToText(activity);
                        if (cs != null) holder[0] = cs.toString();
                    }
                }
            } catch (Exception ignored) {
            } finally {
                synchronized (latch) {
                    latch.notifyAll();
                }
            }
        });
        synchronized (latch) {
            try {
                latch.wait(800);
            } catch (InterruptedException ignored) {
            }
        }
        return holder[0];
    }

    @JavascriptInterface
    public void setSystemBars(String hexColor, boolean isDarkTheme) {
        activity.applySystemBars(hexColor, isDarkTheme);
    }

    @JavascriptInterface
    public boolean hasCameraPermission() {
        return activity.checkSelfPermission(android.Manifest.permission.CAMERA)
                == android.content.pm.PackageManager.PERMISSION_GRANTED;
    }

    @JavascriptInterface
    public void openAppSettings() {
        activity.runOnUiThread(() -> {
            try {
                Intent intent = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                        Uri.parse("package:" + activity.getPackageName()));
                intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                activity.startActivity(intent);
            } catch (Exception ignored) {
            }
        });
    }

    /**
     * Fetches latest release metadata from GitHub Releases API, falling back automatically to
     * rate-limit-free releases.atom + expanded_assets and China mirror proxies if needed.
     */
    @JavascriptInterface
    public String fetchReleaseMetadata(String repo) {
        try {
            if (repo == null || !repo.matches("[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+")) {
                return errorJson("仓库名称格式不正确");
            }

            // 1. Try GitHub REST API first
            try {
                String apiJson = httpGetString("https://api.github.com/repos/" + repo + "/releases/latest", 9000);
                JSONObject rel = new JSONObject(apiJson);
                String tag = rel.optString("tag_name", "");
                String body = rel.optString("body", "");
                JSONArray assets = rel.optJSONArray("assets");
                String apkName = "";
                String apkUrl = "";
                String shaUrl = "";
                if (assets != null) {
                    for (int i = 0; i < assets.length(); i++) {
                        JSONObject a = assets.getJSONObject(i);
                        String n = a.optString("name", "");
                        String u = a.optString("browser_download_url", "");
                        if (n.toLowerCase(Locale.ROOT).endsWith(".apk") && apkUrl.isEmpty()) {
                            apkName = n;
                            apkUrl = u;
                        } else if (n.toLowerCase(Locale.ROOT).contains("sha256") && shaUrl.isEmpty()) {
                            shaUrl = u;
                        }
                    }
                }
                String sha256 = resolveSha256ForAsset(shaUrl, apkName);
                return buildReleaseJson(tag, body, apkName, apkUrl, sha256);
            } catch (Exception ignored) {
                // Fall back to releases.atom (unauthenticated, higher reliability)
            }

            // 2. Fallback: releases.atom + expanded_assets
            String atomUrl = "https://github.com/" + repo + "/releases.atom";
            String atomXml = httpGetStringWithMirrorFallback(atomUrl, 10000);
            Matcher entryM = Pattern.compile("<entry>([\\s\\S]*?)</entry>").matcher(atomXml);
            if (!entryM.find()) {
                return "";
            }
            String entry = entryM.group(1);
            Matcher linkM = Pattern.compile("releases/tag/([^\"'<\\s]+)").matcher(entry);
            if (!linkM.find()) {
                return "";
            }
            String tag = linkM.group(1);
            String expUrl = "https://github.com/" + repo + "/releases/expanded_assets/" + tag;
            String expHtml = httpGetStringWithMirrorFallback(expUrl, 10000);

            String apkName = "";
            String apkUrl = "";
            String shaUrl = "";
            Matcher assetM = Pattern.compile("href=\"(/" + Pattern.quote(repo) + "/releases/download/[^\"']+?)\"").matcher(expHtml);
            while (assetM.find()) {
                String path = assetM.group(1);
                String name = path.substring(path.lastIndexOf('/') + 1);
                String full = "https://github.com" + path;
                if (name.toLowerCase(Locale.ROOT).endsWith(".apk") && apkUrl.isEmpty()) {
                    apkName = name;
                    apkUrl = full;
                } else if (name.toLowerCase(Locale.ROOT).contains("sha256") && shaUrl.isEmpty()) {
                    shaUrl = full;
                }
            }
            String sha256 = resolveSha256ForAsset(shaUrl, apkName);
            return buildReleaseJson(tag, "", apkName, apkUrl, sha256);
        } catch (Exception e) {
            return errorJson(e.getMessage() != null ? e.getMessage() : "拉取发布信息失败");
        }
    }

    @JavascriptInterface
    public void downloadAndInstallApk(String apkUrl, String apkName, String expectedSha256) {
        new Thread(() -> {
            try {
                if (!isTrustedGitHubDownloadUrl(apkUrl)) {
                    notifyUpdateError("仅允许从受信任的 GitHub Releases 地址下载安装包");
                    return;
                }

                String safeName = sanitizeApkFileName(apkName);
                File updatesDir = new File(activity.getCacheDir(), "updates");
                if (!updatesDir.exists()) updatesDir.mkdirs();
                // Clean old cached APKs
                File[] oldFiles = updatesDir.listFiles();
                if (oldFiles != null) {
                    for (File f : oldFiles) {
                        if (f.isFile()) f.delete();
                    }
                }

                File targetApk = new File(updatesDir, safeName);
                notifyUpdateProgress(5, "正在连接下载通道…");

                boolean downloaded = tryDownloadFile(apkUrl, targetApk, "GitHub 直连");
                if (!downloaded) {
                    for (String prefix : CHINA_MIRROR_PREFIXES) {
                        notifyUpdateProgress(8, "直连较慢，正在切换国内加速通道…");
                        if (tryDownloadFile(prefix + apkUrl, targetApk, "加速通道")) {
                            downloaded = true;
                            break;
                        }
                    }
                }

                if (!downloaded || !targetApk.isFile() || targetApk.length() < 10000) {
                    targetApk.delete();
                    notifyUpdateError("安装包下载失败，请检查网络连接后重试");
                    return;
                }

                // Mandatory SHA-256 verification whenever digest is present
                notifyUpdateProgress(94, "正在校验安装包 SHA-256 指纹…");
                String actualSha = computeFileSha256(targetApk);
                if (expectedSha256 != null && expectedSha256.trim().length() == 64) {
                    if (!actualSha.equalsIgnoreCase(expectedSha256.trim())) {
                        targetApk.delete();
                        notifyUpdateError("SHA-256 校验未通过，已拦截安装以保护安全");
                        return;
                    }
                }

                notifyUpdateProgress(100, "校验通过，正在拉起系统安装…");
                activity.runOnUiThread(() -> requestInstallApk(targetApk));
            } catch (Exception e) {
                notifyUpdateError(e.getMessage() != null ? e.getMessage() : "更新异常");
            }
        }, "pt-apk-updater").start();
    }

    private void requestInstallApk(File apkFile) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !activity.getPackageManager().canRequestPackageInstalls()) {
            pendingInstallApk = apkFile;
            Toast.makeText(activity, "请开启「允许安装未知应用」后返回，将自动继续安装", Toast.LENGTH_LONG).show();
            Intent settingsIntent = new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                    Uri.parse("package:" + activity.getPackageName()));
            settingsIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            activity.startActivity(settingsIntent);
            return;
        }
        launchApkInstaller(apkFile);
    }

    private void launchApkInstaller(File apkFile) {
        try {
            Uri contentUri = ApkUpdateProvider.uriForFile(apkFile.getName());
            Intent intent = new Intent(Intent.ACTION_VIEW);
            intent.setDataAndType(contentUri, "application/vnd.android.package-archive");
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_ACTIVITY_NEW_TASK);
            activity.startActivity(intent);
        } catch (Exception e) {
            notifyUpdateError("无法拉起安装程序：" + e.getMessage());
        }
    }

    private boolean tryDownloadFile(String urlStr, File dest, String channelLabel) {
        HttpURLConnection conn = null;
        try {
            conn = openConnectionFollowRedirects(urlStr, 12000, 30000);
            int code = conn.getResponseCode();
            if (code != 200) return false;
            long total = conn.getContentLengthLong();
            try (InputStream in = new BufferedInputStream(conn.getInputStream());
                 FileOutputStream out = new FileOutputStream(dest)) {
                byte[] buf = new byte[16384];
                long readSum = 0;
                int n;
                int lastPct = -1;
                while ((n = in.read(buf)) != -1) {
                    out.write(buf, 0, n);
                    readSum += n;
                    if (total > 0) {
                        int pct = (int) Math.min(92, 10 + (readSum * 82 / total));
                        if (pct != lastPct) {
                            lastPct = pct;
                            notifyUpdateProgress(pct, "正在通过" + channelLabel + "下载 (" + (readSum / 1024) + " KB)…");
                        }
                    }
                }
                out.flush();
            }
            return dest.length() > 10000;
        } catch (Exception e) {
            if (dest.exists()) dest.delete();
            return false;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private String resolveSha256ForAsset(String shaUrl, String apkName) {
        if (shaUrl == null || shaUrl.isEmpty() || apkName == null || apkName.isEmpty()) return "";
        try {
            String text = httpGetStringWithMirrorFallback(shaUrl, 8000);
            for (String line : text.split("\\r?\\n")) {
                if (line.contains(apkName)) {
                    Matcher m = Pattern.compile("([a-fA-F0-9]{64})").matcher(line);
                    if (m.find()) return m.group(1).toLowerCase(Locale.ROOT);
                }
            }
        } catch (Exception ignored) {
        }
        return "";
    }

    private String httpGetStringWithMirrorFallback(String url, int timeoutMs) throws Exception {
        try {
            return httpGetString(url, timeoutMs);
        } catch (Exception first) {
            for (String prefix : CHINA_MIRROR_PREFIXES) {
                try {
                    return httpGetString(prefix + url, timeoutMs);
                } catch (Exception ignored) {
                }
            }
            throw first;
        }
    }

    private static String httpGetString(String urlStr, int timeoutMs) throws Exception {
        HttpURLConnection conn = openConnectionFollowRedirects(urlStr, timeoutMs, timeoutMs);
        try {
            int code = conn.getResponseCode();
            if (code < 200 || code >= 300) {
                throw new Exception("HTTP " + code);
            }
            try (InputStream in = conn.getInputStream();
                 ByteArrayOutputStream bos = new ByteArrayOutputStream()) {
                byte[] buf = new byte[8192];
                int n;
                while ((n = in.read(buf)) != -1) bos.write(buf, 0, n);
                return bos.toString("UTF-8");
            }
        } finally {
            conn.disconnect();
        }
    }

    private static HttpURLConnection openConnectionFollowRedirects(String urlStr, int connectTimeout, int readTimeout) throws Exception {
        String current = urlStr;
        for (int hops = 0; hops < 6; hops++) {
            HttpURLConnection conn = (HttpURLConnection) new URL(current).openConnection();
            conn.setInstanceFollowRedirects(false);
            conn.setConnectTimeout(connectTimeout);
            conn.setReadTimeout(readTimeout);
            conn.setRequestProperty("User-Agent", "PaperTodo-Mobile/1.0");
            int code = conn.getResponseCode();
            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                String loc = conn.getHeaderField("Location");
                conn.disconnect();
                if (loc == null || !loc.startsWith("https://")) {
                    throw new Exception("拒绝非 HTTPS 重定向");
                }
                current = loc;
                continue;
            }
            return conn;
        }
        throw new Exception("重定向次数过多");
    }

    private static boolean isTrustedGitHubDownloadUrl(String urlStr) {
        if (urlStr == null || !urlStr.startsWith("https://")) return false;
        try {
            String host = new URL(urlStr).getHost().toLowerCase(Locale.ROOT);
            return host.equals("github.com")
                    || host.endsWith(".githubusercontent.com")
                    || host.equals("objects.githubusercontent.com")
                    || host.equals("release-assets.githubusercontent.com");
        } catch (Exception e) {
            return false;
        }
    }

    private static String sanitizeApkFileName(String raw) {
        String base = (raw == null ? "PaperTodo-Mobile.apk" : raw).replaceAll("[^A-Za-z0-9._-]", "_");
        if (!base.toLowerCase(Locale.ROOT).endsWith(".apk")) base += ".apk";
        return base;
    }

    private static String computeFileSha256(File file) throws Exception {
        MessageDigest md = MessageDigest.getInstance("SHA-256");
        try (FileInputStream fis = new FileInputStream(file)) {
            byte[] buf = new byte[16384];
            int n;
            while ((n = fis.read(buf)) != -1) md.update(buf, 0, n);
        }
        return toHex(md.digest());
    }

    private static String toHex(byte[] bytes) {
        StringBuilder sb = new StringBuilder(bytes.length * 2);
        for (byte b : bytes) sb.append(String.format(Locale.ROOT, "%02x", b & 0xFF));
        return sb.toString();
    }

    private static String buildReleaseJson(String tag, String notes, String apkName, String apkUrl, String sha256) throws Exception {
        String ver = tag != null ? tag.replaceFirst("^[vV]", "") : "";
        Matcher vm = Pattern.compile("(\\d+\\.\\d+(?:\\.\\d+)?)").matcher(ver);
        if (vm.find()) ver = vm.group(1);
        JSONObject obj = new JSONObject();
        obj.put("tag", tag != null ? tag : "");
        obj.put("version", ver);
        obj.put("notes", notes != null ? (notes.length() > 800 ? notes.substring(0, 800) : notes) : "");
        obj.put("apkName", apkName != null ? apkName : "");
        obj.put("apkUrl", apkUrl != null ? apkUrl : "");
        obj.put("sha256", sha256 != null ? sha256 : "");
        return obj.toString();
    }

    private static String errorJson(String message) {
        try {
            JSONObject obj = new JSONObject();
            obj.put("error", message);
            return obj.toString();
        } catch (Exception e) {
            return "{\"error\":\"unknown\"}";
        }
    }

    private void notifyUpdateProgress(int pct, String msg) {
        String escaped = JSONObject.quote(msg != null ? msg : "");
        activity.evalJs("window.__onUpdateProgress && window.__onUpdateProgress(" + pct + ", " + escaped + ");");
    }

    private void notifyUpdateError(String msg) {
        String escaped = JSONObject.quote(msg != null ? msg : "");
        activity.evalJs("window.__onUpdateError && window.__onUpdateError(" + escaped + ");");
    }
}
