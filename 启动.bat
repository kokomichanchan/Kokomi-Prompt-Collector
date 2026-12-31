@echo off
cd /d "%~dp0"
title 扣扣米提示词收集器
where python >nul 2>nul
if errorlevel 1 (
  echo.
  echo  没有找到 Python。
  echo  请先安装 Python 3.10 或更高版本：https://www.python.org/downloads/
  echo  安装时一定要勾选 "Add python.exe to PATH"，装好后再双击本文件。
  echo.
  pause
  exit /b 1
)
python "%~dp0app\launcher.py"
if errorlevel 1 pause
