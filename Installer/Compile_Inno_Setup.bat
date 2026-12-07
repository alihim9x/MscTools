@echo off
title Bien dich Inno Setup MscTools...
cd /d "%~dp0"
"C:\Program Files\Inno Setup 7\ISCC.exe" "MscTools_Setup.iss"
if %ERRORLEVEL% EQU 0 (
    echo Dang ky so bang chung chi KienHas...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object { $_.Subject -match 'CN=KienHas' } | Select-Object -First 1; if ($cert) { Set-AuthenticodeSignature -FilePath '..\release\MscTools_Setup.exe' -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com' | Out-Null; Write-Host '  -> Da ky so thanh cong boi KienHas!' -ForegroundColor Green } else { Write-Warning 'Chua tim thay cert KienHas trong Cert Store.' }"
    echo.
    echo ==============================================================
    echo BIEN DICH & KY SO THANH CONG! File setup: release\MscTools_Setup.exe
    echo ==============================================================
) else (
    echo.
    echo [LOI] Khong the bien dich Inno Setup. Vui long kiem tra lai.
)
pause
