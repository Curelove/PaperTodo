#!/usr/bin/env python3
"""
Builds and signs the lightweight PaperTodo Mobile Android APK using pure JDK + Android SDK
(aapt2, javac, d8, zipalign, apksigner) with zero Gradle/AndroidX overhead.

Keystore lookup order:
1. Env PAPERTODO_KEYSTORE_PATH / PAPERTODO_KEYSTORE_PASS / PAPERTODO_KEY_ALIAS
2. Local persistent keystore at <repo>/.local-secrets/papertodo_mobile_release.jks (gitignored,
   auto-generated once so all future GitHub Release APKs keep the exact same signing identity)
"""
from __future__ import annotations

import argparse
import glob
import hashlib
import os
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

ANDROID_DIR = Path(__file__).resolve().parent
MOBILE_DIR = ANDROID_DIR.parent
REPO_ROOT = MOBILE_DIR.parent
WEB_DIR = MOBILE_DIR / "web"


def find_jdk() -> Path:
    candidates = []
    if os.environ.get("JAVA_HOME"):
        candidates.append(Path(os.environ["JAVA_HOME"]))
    home = Path.home()
    candidates.extend(sorted((home / ".jdks").glob("*"), reverse=True))
    for base in [Path(r"C:\Program Files\Eclipse Adoptium"), Path(r"C:\Program Files\Java"), Path("/usr/lib/jvm")]:
        if base.is_dir():
            candidates.extend(sorted(base.glob("*"), reverse=True))
    for c in candidates:
        exe = c / "bin" / ("javac.exe" if os.name == "nt" else "javac")
        if exe.is_file():
            return c
    raise FileNotFoundError("JDK (javac) not found. Set JAVA_HOME or install JDK 17.")


def find_android_sdk() -> Path:
    candidates = []
    for var in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        if os.environ.get(var):
            candidates.append(Path(os.environ[var]))
    if os.name == "nt":
        local_app = os.environ.get("LOCALAPPDATA", "")
        if local_app:
            candidates.append(Path(local_app) / "Android" / "Sdk")
    else:
        candidates.append(Path.home() / "Android" / "Sdk")
        candidates.append(Path("/usr/local/lib/android/sdk"))
    for c in candidates:
        if (c / "build-tools").is_dir() and (c / "platforms").is_dir():
            return c
    raise FileNotFoundError("Android SDK not found. Set ANDROID_HOME.")


def pick_latest_subdir(parent: Path) -> Path:
    dirs = [d for d in parent.iterdir() if d.is_dir()]
    if not dirs:
        raise FileNotFoundError(f"No subdirectories in {parent}")
    dirs.sort(key=lambda p: [int(x) if x.isdigit() else x for x in re.split(r"(\d+)", p.name)], reverse=True)
    return dirs[0]


def run_cmd(cmd: list[str], env: dict[str, str] | None = None) -> str:
    print("[EXEC]", " ".join(cmd), flush=True)
    res = subprocess.run(cmd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if res.returncode != 0:
        if res.stdout.strip():
            print("STDOUT:\n", res.stdout)
        if res.stderr.strip():
            print("STDERR:\n", res.stderr)
        raise RuntimeError(f"Command failed ({res.returncode}): {cmd[0]}")
    if res.stdout.strip():
        print(res.stdout.strip())
    return res.stdout


def ensure_keystore(keytool_exe: Path, env: dict[str, str]) -> tuple[Path, str, str]:
    env_path = os.environ.get("PAPERTODO_KEYSTORE_PATH", "").strip()
    env_pass = os.environ.get("PAPERTODO_KEYSTORE_PASS", "").strip()
    env_alias = os.environ.get("PAPERTODO_KEY_ALIAS", "papertodo").strip() or "papertodo"
    if env_path:
        ks = Path(env_path)
        if not ks.is_file():
            raise FileNotFoundError(f"Keystore not found at PAPERTODO_KEYSTORE_PATH: {ks}")
        return ks, env_pass or "PaperTodoRelease2026!", env_alias

    secret_dir = REPO_ROOT / ".local-secrets"
    secret_dir.mkdir(parents=True, exist_ok=True)
    ks_path = secret_dir / "papertodo_mobile_release.jks"
    pass_file = secret_dir / "papertodo_mobile_release.pass"
    alias = "papertodo"

    if ks_path.is_file() and pass_file.is_file():
        return ks_path, pass_file.read_text(encoding="utf-8").strip(), alias

    ks_pass = secrets.token_urlsafe(20)
    # Generate keystore in pure-ASCII temp path first to avoid non-ASCII Windows CLI issues
    with tempfile.TemporaryDirectory(prefix="pt_ks_") as td:
        tmp_ks = Path(td) / "release.jks"
        run_cmd([
            str(keytool_exe), "-genkeypair", "-v",
            "-keystore", str(tmp_ks),
            "-storetype", "PKCS12",
            "-storepass", ks_pass,
            "-keypass", ks_pass,
            "-alias", alias,
            "-keyalg", "RSA",
            "-keysize", "2048",
            "-validity", "10000",
            "-dname", "CN=PaperTodo Mobile, OU=Personal, O=Curelove, L=CN, S=CN, C=CN"
        ], env=env)
        shutil.copy2(tmp_ks, ks_path)
    pass_file.write_text(ks_pass, encoding="utf-8")
    print(f"[OK] Generated persistent local keystore: {ks_path}")
    return ks_path, ks_pass, alias


def read_manifest_version(manifest_path: Path) -> tuple[str, str]:
    txt = manifest_path.read_text(encoding="utf-8")
    vm = re.search(r'android:versionName="([^"]+)"', txt)
    vc = re.search(r'android:versionCode="([^"]+)"', txt)
    return (vm.group(1) if vm else "1.0.0"), (vc.group(1) if vc else "1")


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    parser = argparse.ArgumentParser(description="Build & sign PaperTodo Mobile APK")
    parser.add_argument("--out", default="", help="Output APK path")
    args = parser.parse_args()

    jdk = find_jdk()
    sdk = find_android_sdk()
    bt_dir = pick_latest_subdir(sdk / "build-tools")
    plat_dir = pick_latest_subdir(sdk / "platforms")

    ext_exe = ".exe" if os.name == "nt" else ""
    ext_bat = ".bat" if os.name == "nt" else ""
    javac_exe = jdk / "bin" / f"javac{ext_exe}"
    keytool_exe = jdk / "bin" / f"keytool{ext_exe}"
    aapt2_exe = bt_dir / f"aapt2{ext_exe}"
    d8_exe = bt_dir / f"d8{ext_bat}"
    zipalign_exe = bt_dir / f"zipalign{ext_exe}"
    apksigner_exe = bt_dir / f"apksigner{ext_bat}"
    android_jar = plat_dir / "android.jar"

    env = os.environ.copy()
    env["JAVA_HOME"] = str(jdk)
    env["PATH"] = str(jdk / "bin") + os.pathsep + env.get("PATH", "")

    ks_path, ks_pass, ks_alias = ensure_keystore(keytool_exe, env)
    ver_name, ver_code = read_manifest_version(ANDROID_DIR / "AndroidManifest.xml")

    out_path = Path(args.out) if args.out else (REPO_ROOT / "release" / f"PaperTodo-Mobile-v{ver_name}.apk")
    out_path.parent.mkdir(parents=True, exist_ok=True)

    # Pure-ASCII temp workspace prevents Windows non-ASCII tool bugs (aapt2/javac/apksigner)
    with tempfile.TemporaryDirectory(prefix="pt_apk_") as td:
        work = Path(td)
        proj = work / "proj"
        assets = work / "assets"
        gen_dir = work / "gen"
        classes_dir = work / "classes"
        dex_dir = work / "dex"
        shutil.copytree(ANDROID_DIR / "res", proj / "res")
        shutil.copytree(ANDROID_DIR / "src", proj / "src")
        shutil.copy2(ANDROID_DIR / "AndroidManifest.xml", proj / "AndroidManifest.xml")
        shutil.copytree(WEB_DIR, assets)
        tmp_ks = work / "sign.jks"
        shutil.copy2(ks_path, tmp_ks)

        gen_dir.mkdir()
        classes_dir.mkdir()
        dex_dir.mkdir()

        res_zip = work / "compiled_res.zip"
        res_apk = work / "res_unsigned.apk"
        aligned_apk = work / "aligned.apk"
        signed_apk = work / "signed.apk"

        run_cmd([str(aapt2_exe), "compile", "--dir", str(proj / "res"), "-o", str(res_zip)], env=env)
        run_cmd([
            str(aapt2_exe), "link",
            "-I", str(android_jar),
            "--manifest", str(proj / "AndroidManifest.xml"),
            "-A", str(assets),
            "--java", str(gen_dir),
            "--auto-add-overlay",
            "-o", str(res_apk),
            str(res_zip)
        ], env=env)

        java_srcs = [str(p) for p in list((proj / "src").rglob("*.java")) + list(gen_dir.rglob("*.java"))]
        run_cmd([
            str(javac_exe), "-encoding", "UTF-8", "--release", "11",
            "-cp", str(android_jar),
            "-d", str(classes_dir)
        ] + java_srcs, env=env)

        class_files = [str(p) for p in classes_dir.rglob("*.class")]
        run_cmd([
            str(d8_exe), "--min-api", "29",
            "--lib", str(android_jar),
            "--output", str(dex_dir)
        ] + class_files, env=env)

        # Inject classes.dex into APK zip
        with zipfile.ZipFile(res_apk, "a", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.write(dex_dir / "classes.dex", "classes.dex")

        run_cmd([str(zipalign_exe), "-f", "-p", "4", str(res_apk), str(aligned_apk)], env=env)
        run_cmd([
            str(apksigner_exe), "sign",
            "--ks", str(tmp_ks),
            "--ks-key-alias", ks_alias,
            "--ks-pass", f"pass:{ks_pass}",
            "--key-pass", f"pass:{ks_pass}",
            "--v1-signing-enabled", "true",
            "--v2-signing-enabled", "true",
            "--v3-signing-enabled", "true",
            "--out", str(signed_apk),
            str(aligned_apk)
        ], env=env)

        run_cmd([str(apksigner_exe), "verify", "--verbose", str(signed_apk)], env=env)
        shutil.copy2(signed_apk, out_path)

    digest = sha256_file(out_path)
    print(f"\n[SUCCESS] APK built & verified: {out_path}")
    print(f"          Version: v{ver_name} (code {ver_code})")
    print(f"          Size:    {out_path.stat().st_size:,} bytes ({out_path.stat().st_size / 1024:.1f} KB)")
    print(f"          SHA-256: {digest}")


if __name__ == "__main__":
    main()
