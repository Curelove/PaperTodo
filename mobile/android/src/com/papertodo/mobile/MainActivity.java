package com.papertodo.mobile;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.view.View;
import android.view.Window;
import android.view.WindowInsetsController;
import android.webkit.PermissionRequest;
import android.webkit.ValueCallback;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import org.json.JSONObject;

import java.io.InputStream;
import java.util.HashMap;
import java.util.Map;

/**
 * Lightweight native Android shell for PaperTodo Mobile.
 * Serves local assets over a secure virtual HTTPS origin ({@code https://papertodo.local/})
 * so WebCrypto, camera QR scanning, persistent localStorage, and WSS real-time sync work cleanly on Android 10–15.
 */
public final class MainActivity extends Activity {
    private static final String VIRTUAL_HOST = "papertodo.local";
    private static final String START_URL = "https://" + VIRTUAL_HOST + "/index.html";
    private static final int REQ_CAMERA_PERMISSION = 1001;
    private static final int REQ_FILE_CHOOSER = 1002;

    private WebView webView;
    private PaperTodoBridge bridge;
    private String pendingPairingUri;
    private boolean pageLoaded;
    private PermissionRequest pendingVideoPermissionRequest;
    private ValueCallback<Uri[]> pendingFileChooserCallback;

    @SuppressLint("SetJavaScriptEnabled")
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        capturePairingIntent(getIntent());

        webView = new WebView(this);
        webView.setBackgroundColor(Color.parseColor("#F3ECE0"));

        WebSettings s = webView.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setDatabaseEnabled(true);
        s.setUseWideViewPort(true);
        s.setLoadWithOverviewMode(true);
        s.setBuiltInZoomControls(false);
        s.setDisplayZoomControls(false);
        s.setMediaPlaybackRequiresUserGesture(false);
        s.setMixedContentMode(WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE);

        bridge = new PaperTodoBridge(this);
        webView.addJavascriptInterface(bridge, "PaperTodoNative");

        webView.setWebChromeClient(new WebChromeClient() {
            @Override
            public void onPermissionRequest(PermissionRequest request) {
                if (request == null) return;
                Uri origin = request.getOrigin();
                if (origin == null || !VIRTUAL_HOST.equalsIgnoreCase(origin.getHost())) {
                    request.deny();
                    return;
                }
                boolean wantsVideo = false;
                String[] resources = request.getResources();
                if (resources != null) {
                    for (String r : resources) {
                        if (PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(r)) {
                            wantsVideo = true;
                            break;
                        }
                    }
                }
                if (!wantsVideo) {
                    request.deny();
                    return;
                }
                runOnUiThread(() -> {
                    if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                        request.grant(new String[]{PermissionRequest.RESOURCE_VIDEO_CAPTURE});
                    } else {
                        if (pendingVideoPermissionRequest != null) {
                            try {
                                pendingVideoPermissionRequest.deny();
                            } catch (Exception ignored) {
                            }
                        }
                        pendingVideoPermissionRequest = request;
                        requestPermissions(new String[]{Manifest.permission.CAMERA}, REQ_CAMERA_PERMISSION);
                    }
                });
            }

            @Override
            public void onPermissionRequestCanceled(PermissionRequest request) {
                if (pendingVideoPermissionRequest == request) {
                    pendingVideoPermissionRequest = null;
                }
            }

            @Override
            public boolean onShowFileChooser(WebView view, ValueCallback<Uri[]> filePathCallback, FileChooserParams fileChooserParams) {
                if (pendingFileChooserCallback != null) {
                    try {
                        pendingFileChooserCallback.onReceiveValue(null);
                    } catch (Exception ignored) {
                    }
                    pendingFileChooserCallback = null;
                }
                pendingFileChooserCallback = filePathCallback;
                try {
                    Intent pick = new Intent(Intent.ACTION_GET_CONTENT);
                    pick.addCategory(Intent.CATEGORY_OPENABLE);
                    pick.setType("image/*");
                    Intent chooser = Intent.createChooser(pick, "选择二维码图片");
                    startActivityForResult(chooser, REQ_FILE_CHOOSER);
                    return true;
                } catch (Exception e) {
                    if (pendingFileChooserCallback != null) {
                        pendingFileChooserCallback.onReceiveValue(null);
                        pendingFileChooserCallback = null;
                    }
                    return false;
                }
            }
        });
        webView.setWebViewClient(new WebViewClient() {
            @Override
            public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                Uri uri = request.getUrl();
                if (uri != null && VIRTUAL_HOST.equalsIgnoreCase(uri.getHost())) {
                    String path = uri.getPath();
                    if (path == null || path.isEmpty() || "/".equals(path)) {
                        path = "index.html";
                    } else if (path.startsWith("/")) {
                        path = path.substring(1);
                    }
                    try {
                        InputStream is = getAssets().open(path);
                        String mime = guessMime(path);
                        Map<String, String> headers = new HashMap<>();
                        headers.put("Cache-Control", "no-store");
                        return new WebResourceResponse(mime, "UTF-8", 200, "OK", headers, is);
                    } catch (Exception ignored) {
                        return new WebResourceResponse("text/plain", "UTF-8", 404, "Not Found", null, null);
                    }
                }
                return super.shouldInterceptRequest(view, request);
            }

            @Override
            public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                Uri uri = request.getUrl();
                if (uri == null) return false;
                if (VIRTUAL_HOST.equalsIgnoreCase(uri.getHost())) {
                    return false;
                }
                if ("papertodo-sync".equalsIgnoreCase(uri.getScheme())) {
                    deliverPairingUri(uri.toString());
                    return true;
                }
                try {
                    Intent ext = new Intent(Intent.ACTION_VIEW, uri);
                    ext.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                    startActivity(ext);
                } catch (Exception ignored) {
                }
                return true;
            }

            @Override
            public void onPageFinished(WebView view, String url) {
                super.onPageFinished(view, url);
                pageLoaded = true;
                if (pendingPairingUri != null) {
                    String u = pendingPairingUri;
                    pendingPairingUri = null;
                    deliverPairingUri(u);
                }
            }
        });

        setContentView(webView);
        webView.loadUrl(START_URL);
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        capturePairingIntent(intent);
        if (pageLoaded && pendingPairingUri != null) {
            String u = pendingPairingUri;
            pendingPairingUri = null;
            deliverPairingUri(u);
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (bridge != null) {
            bridge.onActivityResumed();
        }
        evalJs("window.__onNativeResume && window.__onNativeResume();");
    }

    @Override
    protected void onPause() {
        evalJs("window.__onNativePause && window.__onNativePause();");
        super.onPause();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == REQ_CAMERA_PERMISSION) {
            PermissionRequest pending = pendingVideoPermissionRequest;
            pendingVideoPermissionRequest = null;
            boolean granted = grantResults != null && grantResults.length > 0
                    && grantResults[0] == PackageManager.PERMISSION_GRANTED;
            if (pending != null) {
                try {
                    if (granted) {
                        pending.grant(new String[]{PermissionRequest.RESOURCE_VIDEO_CAPTURE});
                    } else {
                        pending.deny();
                    }
                } catch (Exception ignored) {
                }
            }
        }
    }

    @SuppressWarnings("deprecation")
    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQ_FILE_CHOOSER) {
            ValueCallback<Uri[]> cb = pendingFileChooserCallback;
            pendingFileChooserCallback = null;
            if (cb != null) {
                Uri[] result = null;
                if (resultCode == RESULT_OK && data != null) {
                    Uri single = data.getData();
                    if (single != null) {
                        result = new Uri[]{single};
                    } else {
                        result = WebChromeClient.FileChooserParams.parseResult(resultCode, data);
                    }
                }
                try {
                    cb.onReceiveValue(result);
                } catch (Exception ignored) {
                }
            }
        }
    }

    @SuppressWarnings("deprecation")
    @Override
    public void onBackPressed() {
        if (webView != null) {
            webView.evaluateJavascript("window.__onNativeBackPressed ? window.__onNativeBackPressed() : false;", value -> {
                if (!"true".equals(value)) {
                    runOnUiThread(() -> MainActivity.super.onBackPressed());
                }
            });
            return;
        }
        super.onBackPressed();
    }

    public void evalJs(String script) {
        runOnUiThread(() -> {
            if (webView != null) {
                webView.evaluateJavascript(script, null);
            }
        });
    }

    @SuppressWarnings("deprecation")
    public void applySystemBars(String hexColor, boolean isDarkTheme) {
        runOnUiThread(() -> {
            try {
                int color = Color.parseColor(hexColor);
                Window w = getWindow();
                w.setStatusBarColor(color);
                w.setNavigationBarColor(color);
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    WindowInsetsController ctrl = w.getInsetsController();
                    if (ctrl != null) {
                        int mask = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS
                                | WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
                        ctrl.setSystemBarsAppearance(isDarkTheme ? 0 : mask, mask);
                    }
                } else {
                    int flags = w.getDecorView().getSystemUiVisibility();
                    if (isDarkTheme) {
                        flags &= ~View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                    } else {
                        flags |= View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                    }
                    w.getDecorView().setSystemUiVisibility(flags);
                }
            } catch (Exception ignored) {
            }
        });
    }

    private void capturePairingIntent(Intent intent) {
        if (intent == null) return;
        Uri data = intent.getData();
        if (data != null && "papertodo-sync".equalsIgnoreCase(data.getScheme())) {
            pendingPairingUri = data.toString();
        }
    }

    private void deliverPairingUri(String uri) {
        evalJs("window.__onNativePairingUri && window.__onNativePairingUri(" + JSONObject.quote(uri) + ");");
    }

    private static String guessMime(String path) {
        if (path.endsWith(".html")) return "text/html";
        if (path.endsWith(".css")) return "text/css";
        if (path.endsWith(".js")) return "application/javascript";
        if (path.endsWith(".svg")) return "image/svg+xml";
        if (path.endsWith(".json")) return "application/json";
        if (path.endsWith(".png")) return "image/png";
        return "application/octet-stream";
    }
}
