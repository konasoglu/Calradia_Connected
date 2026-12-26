@echo off
title Calradia Connected - Windows Firewall Port Izni (Radmin VPN / LAN)
echo ============================================================================
echo  Calradia Connected - Windows Guvenlik Duvari Port Izni (UDP 4200 / TCP 4201)
echo ============================================================================
echo.
echo [TR] Radmin VPN ve Yerel Ag (LAN) uzerinden arkadaslarinizin baglanabilmesi
echo      icin UDP 4200 ve TCP 4201 portlarina izin veriliyor (Yonetici izni gerekir)...
echo [EN] Opening Windows Firewall ports UDP 4200 (Game) and TCP 4201 (FastDL)
echo      for all profiles (Private + Public / Radmin VPN)...
echo.
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo [!] Yonetici izni isteniyor / Requesting Administrator privileges...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

netsh advfirewall firewall delete rule name="CalradiaConnected-UDP-4200" >nul 2>&1
netsh advfirewall firewall delete rule name="CalradiaConnected-TCP-4201" >nul 2>&1
netsh advfirewall firewall add rule name="CalradiaConnected-UDP-4200" dir=in action=allow protocol=UDP localport=4200 profile=any
netsh advfirewall firewall add rule name="CalradiaConnected-TCP-4201" dir=in action=allow protocol=TCP localport=4201 profile=any

echo.
echo [TR] TAMAMLANDI! UDP 4200 ve TCP 4201 portlari Radmin VPN / LAN icin acildi.
echo [EN] DONE! Ports UDP 4200 and TCP 4201 are now open for Radmin VPN / LAN.
echo.
pause
