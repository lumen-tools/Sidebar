@echo off
rem Fragt einmal nach Administratorrechten und startet dann das wartende Skript.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File \"%~dp0Sidebar-2.5.2\warten.ps1\"'"
