@echo off
cd /d "%~dp0"
pyinstaller --noconfirm --onefile --windowed --name "EquicordManager" --icon "equicord_icon.ico" --add-data "equicord_icon.ico;." --collect-all customtkinter equicord_manager.py
echo.
echo Build finished! Check dist\EquicordManager.exe
pause
