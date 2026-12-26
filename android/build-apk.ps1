$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$AndroidDir = $PSScriptRoot
$AppDir = Join-Path $AndroidDir 'src\gnirehtet-2.5.1\app'
$BuildDir = Join-Path $AndroidDir 'build'
$OutDir = Join-Path $AndroidDir 'out'
$KeystoreDir = Join-Path $AndroidDir 'keystore'
$KeystorePath = Join-Path $KeystoreDir 'usbnetbridge-release.jks'
$KeyAlias = 'usbnetbridge'
$KeyPass = if ($env:USBNETBRIDGE_KEYSTORE_PASSWORD) { $env:USBNETBRIDGE_KEYSTORE_PASSWORD } else { throw 'Set USBNETBRIDGE_KEYSTORE_PASSWORD environment variable before building the signed APK.' }
$OutApk = Join-Path $OutDir 'gnirehtet.apk'

# Locate portable JDK
$JdkBin = Get-ChildItem -Path (Join-Path $RepoRoot 'tools\jdk') -Recurse -Filter 'javac.exe' -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty DirectoryName
if (-not $JdkBin) { throw "Portable JDK not found under tools\jdk" }
$JavaExe = Join-Path $JdkBin 'java.exe'
$JavacExe = Join-Path $JdkBin 'javac.exe'
$KeytoolExe = Join-Path $JdkBin 'keytool.exe'

# Locate Android build-tools and android.jar
$SdkRoot = Join-Path $RepoRoot 'tools\android-sdk'
$Aapt2Exe = Get-ChildItem -Path (Join-Path $SdkRoot 'build-tools') -Recurse -Filter 'aapt2.exe' |
    Select-Object -First 1 -ExpandProperty FullName
$BuildToolsDir = Split-Path -Parent $Aapt2Exe
$ZipalignExe = Join-Path $BuildToolsDir 'zipalign.exe'
$D8Jar = Join-Path $BuildToolsDir 'lib\d8.jar'
$ApksignerJar = Join-Path $BuildToolsDir 'lib\apksigner.jar'
$AndroidJar = Get-ChildItem -Path (Join-Path $SdkRoot 'platforms') -Recurse -Filter 'android.jar' |
    Select-Object -First 1 -ExpandProperty FullName

if (-not (Test-Path $Aapt2Exe)) { throw "aapt2.exe not found" }
if (-not (Test-Path $ZipalignExe)) { throw "zipalign.exe not found" }
if (-not (Test-Path $D8Jar)) { throw "d8.jar not found" }
if (-not (Test-Path $ApksignerJar)) { throw "apksigner.jar not found" }
if (-not (Test-Path $AndroidJar)) { throw "android.jar not found" }

Write-Host "JDK:         $JdkBin"
Write-Host "Build-Tools: $BuildToolsDir"
Write-Host "Android.jar: $AndroidJar"

# Clean build workspace
if (Test-Path $BuildDir) { Remove-Item -Recurse -Force $BuildDir }
New-Item -ItemType Directory -Force -Path `
    $BuildDir, `
    (Join-Path $BuildDir 'gen'), `
    (Join-Path $BuildDir 'classes'), `
    (Join-Path $BuildDir 'dex'), `
    $OutDir, `
    $KeystoreDir | Out-Null

# Generate deterministic release keystore if absent
if (-not (Test-Path $KeystorePath)) {
    Write-Host "Generating release keystore at $KeystorePath..."
    & $KeytoolExe -genkeypair -v `
        -keystore $KeystorePath `
        -storetype PKCS12 `
        -alias $KeyAlias `
        -keyalg RSA `
        -keysize 2048 `
        -validity 10000 `
        -storepass $KeyPass `
        -keypass $KeyPass `
        -dname 'CN=USBNetBridge, OU=Android, O=USBNetBridge, L=Local, ST=Local, C=US'
    if ($LASTEXITCODE -ne 0) { throw "keytool failed with exit code $LASTEXITCODE" }
}

# Step 1: Compile resources with aapt2
$CompiledRes = Join-Path $BuildDir 'compiled_res.zip'
Write-Host "[1/6] Compiling resources..."
& $Aapt2Exe compile --dir (Join-Path $AppDir 'src\main\res') -o $CompiledRes
if ($LASTEXITCODE -ne 0) { throw "aapt2 compile failed" }

# Step 2: Link resources & manifest, generate R.java
$UnalignedApk = Join-Path $BuildDir 'unaligned.apk'
$GenDir = Join-Path $BuildDir 'gen'
Write-Host "[2/6] Linking resources and AndroidManifest.xml..."
& $Aapt2Exe link `
    -o $UnalignedApk `
    -I $AndroidJar `
    --manifest (Join-Path $AppDir 'src\main\AndroidManifest.xml') `
    --java $GenDir `
    --min-sdk-version 21 `
    --target-sdk-version 29 `
    --version-code 12 `
    --version-name '2.5.1-autostop' `
    $CompiledRes
if ($LASTEXITCODE -ne 0) { throw "aapt2 link failed" }

# Generate BuildConfig.java (release, UTF-8 without BOM)
$BuildConfigDir = Join-Path $GenDir 'com\genymobile\gnirehtet'
New-Item -ItemType Directory -Force -Path $BuildConfigDir | Out-Null
$BuildConfigSource = @'
package com.genymobile.gnirehtet;

public final class BuildConfig {
    public static final boolean DEBUG = false;
    public static final String APPLICATION_ID = "com.genymobile.gnirehtet";
    public static final String BUILD_TYPE = "release";
    public static final int VERSION_CODE = 12;
    public static final String VERSION_NAME = "2.5.1-autostop";
}
'@
[System.IO.File]::WriteAllText((Join-Path $BuildConfigDir 'BuildConfig.java'), $BuildConfigSource, (New-Object System.Text.UTF8Encoding($false)))

# Step 3: Compile Java sources
$ClassesDir = Join-Path $BuildDir 'classes'
$JavaFiles = @(
    Get-ChildItem -Path (Join-Path $AppDir 'src\main\java') -Recurse -Filter '*.java' | Select-Object -ExpandProperty FullName
    Get-ChildItem -Path $GenDir -Recurse -Filter '*.java' | Select-Object -ExpandProperty FullName
)
Write-Host "[3/6] Compiling $($JavaFiles.Count) Java source files..."
& $JavacExe -source 1.8 -target 1.8 -encoding UTF-8 -Xlint:-options -classpath $AndroidJar -d $ClassesDir @JavaFiles
if ($LASTEXITCODE -ne 0) { throw "javac failed" }

# Step 4: Dex compiled classes with d8
$DexDir = Join-Path $BuildDir 'dex'
$ClassFiles = Get-ChildItem -Path $ClassesDir -Recurse -Filter '*.class' | Select-Object -ExpandProperty FullName
Write-Host "[4/6] Dexing $($ClassFiles.Count) class files with d8..."
& $JavaExe -cp $D8Jar com.android.tools.r8.D8 `
    --release `
    --min-api 21 `
    --lib $AndroidJar `
    --output $DexDir `
    @ClassFiles
if ($LASTEXITCODE -ne 0) { throw "d8 failed" }

# Step 5: Package classes.dex into APK and zipalign
Write-Host "[5/6] Packaging classes.dex and running zipalign..."
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$DexPath = Join-Path $DexDir 'classes.dex'
$Zip = [System.IO.Compression.ZipFile]::Open($UnalignedApk, [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $Existing = $Zip.GetEntry('classes.dex')
    if ($Existing) { $Existing.Delete() }
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($Zip, $DexPath, 'classes.dex', [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
} finally {
    $Zip.Dispose()
}

$AlignedApk = Join-Path $BuildDir 'aligned.apk'
& $ZipalignExe -f -p 4 $UnalignedApk $AlignedApk
if ($LASTEXITCODE -ne 0) { throw "zipalign failed" }

# Step 6: Sign APK with v1 + v2 + v3 schemes
Write-Host "[6/6] Signing APK with apksigner..."
& $JavaExe -jar $ApksignerJar sign `
    --ks $KeystorePath `
    --ks-key-alias $KeyAlias `
    --ks-pass "pass:$KeyPass" `
    --key-pass "pass:$KeyPass" `
    --v1-signing-enabled true `
    --v2-signing-enabled true `
    --v3-signing-enabled true `
    --out $OutApk `
    $AlignedApk
if ($LASTEXITCODE -ne 0) { throw "apksigner sign failed" }

# Clean up .idsig if created alongside output
$Idsig = "$OutApk.idsig"
if (Test-Path $Idsig) { Remove-Item -Force $Idsig }

Write-Host ""
Write-Host "=== VERIFYING APK ==="
& $JavaExe -jar $ApksignerJar verify --verbose --print-certs $OutApk
if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed" }

Write-Host ""
Write-Host "=== AAPT2 BADGING ==="
& $Aapt2Exe dump badging $OutApk
if ($LASTEXITCODE -ne 0) { throw "aapt2 dump badging failed" }

$Hash = (Get-FileHash -Algorithm SHA256 -Path $OutApk).Hash.ToLowerInvariant()
$Size = (Get-Item $OutApk).Length
Write-Host ""
Write-Host "=== BUILD COMPLETE ==="
Write-Host "APK:    $OutApk"
Write-Host "Size:   $Size bytes"
Write-Host "SHA256: $Hash"
