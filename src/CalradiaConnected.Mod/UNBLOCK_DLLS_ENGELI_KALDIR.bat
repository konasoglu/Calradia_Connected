@echo off
title Calradia Connected - DLL Engeli Kaldir / Unblock DLLs
echo ======================================================================
echo  Calradia Connected - Windows DLL Engeli Kaldirici (Unblock DLLs)
echo ======================================================================
echo.
echo [TR] Internetten indirilen ZIP dosyalarindaki Windows guvenlik engeli
echo      (0x80131515 / "Cannot load CalradiaConnected.Mod.dll") kaldiriliyor...
echo [EN] Removing Windows Mark-of-the-Web block from all module DLLs...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -Path '%~dp0' -Recurse -File | Unblock-File -ErrorAction SilentlyContinue"
echo.
echo [TR] TAMAMLANDI! Tum DLL engelleri kaldirildi. Simdi Bannerlord'u acabilirsiniz.
echo [EN] DONE! All DLLs are unblocked. You can launch Bannerlord now.
echo.
pause
