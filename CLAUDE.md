# Sidebar – Hinweise für KI-Assistenten

- **Den echten Xbox-Modus auf einem GitHub-Testrechner einschalten und darin testen:** siehe
  [`docs/xbox-mode-test/README.md`](docs/xbox-mode-test/README.md). Zuerst dort lesen, bevor am Controller im Xbox-Modus etwas geändert wird.
- Kein Windows in der Claude-Umgebung: Bauen und Testen läuft über GitHub Actions.

## The Game Bar (measured on the runner, December 2026)

- The Game Bar, the task view and every other surface of Windows take a virtual controller of ViGEmBus like a real one. **Never let them see the real one as well** (HidHide's list of programs): every press counts twice, and the Xbox button opens the Game Bar and closes it at once.
- `EnumWindows` and `GetForegroundWindow` do not tell of the open Game Bar. `FindWindowEx` does: a window of `GameBar.exe` that is not cloaked (`GameBarWatch.cs`).
- It opens and works on `windows-11-arm`. The way to test it is in `docs/xbox-mode-test`.
