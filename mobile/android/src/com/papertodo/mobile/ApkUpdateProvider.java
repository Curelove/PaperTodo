package com.papertodo.mobile;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileNotFoundException;
import java.util.List;

/**
 * Zero-dependency secure ContentProvider serving strictly validated downloaded APK files from
 * {@code context.getCacheDir()/updates/*.apk} to the Android Package Installer.
 */
public final class ApkUpdateProvider extends ContentProvider {
    public static final String AUTHORITY = "com.papertodo.mobile.updateprovider";
    private static final String APK_MIME = "application/vnd.android.package-archive";

    public static Uri uriForFile(String fileName) {
        return new Uri.Builder()
                .scheme("content")
                .authority(AUTHORITY)
                .appendPath("updates")
                .appendPath(fileName)
                .build();
    }

    @Override
    public boolean onCreate() {
        return true;
    }

    private File resolveSafeApkFile(Uri uri) throws FileNotFoundException {
        if (getContext() == null || uri == null) {
            throw new FileNotFoundException("Invalid context or URI");
        }
        List<String> segs = uri.getPathSegments();
        if (segs == null || segs.size() != 2 || !"updates".equals(segs.get(0))) {
            throw new FileNotFoundException("Invalid update URI path");
        }
        String name = segs.get(1);
        if (name == null || !name.matches("[A-Za-z0-9._-]+\\.apk")) {
            throw new FileNotFoundException("Invalid APK filename");
        }
        File updatesDir = new File(getContext().getCacheDir(), "updates");
        File target = new File(updatesDir, name);
        try {
            String canonicalDir = updatesDir.getCanonicalPath();
            String canonicalTarget = target.getCanonicalPath();
            if (!canonicalTarget.startsWith(canonicalDir + File.separator)) {
                throw new FileNotFoundException("Path traversal denied");
            }
        } catch (Exception e) {
            throw new FileNotFoundException("Canonical path error");
        }
        if (!target.isFile()) {
            throw new FileNotFoundException("APK not found");
        }
        return target;
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (mode != null && !"r".equals(mode)) {
            throw new SecurityException("Read-only provider");
        }
        File file = resolveSafeApkFile(uri);
        return ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection, String[] selectionArgs, String sortOrder) {
        try {
            File file = resolveSafeApkFile(uri);
            String[] cols = (projection != null && projection.length > 0)
                    ? projection
                    : new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE};
            MatrixCursor cursor = new MatrixCursor(cols, 1);
            Object[] row = new Object[cols.length];
            for (int i = 0; i < cols.length; i++) {
                if (OpenableColumns.DISPLAY_NAME.equals(cols[i])) {
                    row[i] = file.getName();
                } else if (OpenableColumns.SIZE.equals(cols[i])) {
                    row[i] = file.length();
                }
            }
            cursor.addRow(row);
            return cursor;
        } catch (FileNotFoundException e) {
            return null;
        }
    }

    @Override
    public String getType(Uri uri) {
        return APK_MIME;
    }

    @Override
    public Uri insert(Uri uri, ContentValues values) {
        throw new UnsupportedOperationException("Read-only provider");
    }

    @Override
    public int delete(Uri uri, String selection, String[] selectionArgs) {
        throw new UnsupportedOperationException("Read-only provider");
    }

    @Override
    public int update(Uri uri, ContentValues values, String selection, String[] selectionArgs) {
        throw new UnsupportedOperationException("Read-only provider");
    }
}
