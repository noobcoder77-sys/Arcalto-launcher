# Arcalto

A Windows game launcher designed around a console-style interface, local game library and optional, reversible system adjustments.

## What it does
- Game library, cover art, favorites, search and a controller-friendly fullscreen mode.
- Optional per-session power plan changes with restoration of the previous plan, system analysis and disk usage overview.
- An animated system tray indicator with distinct session states.

## Build
On Windows x64, with the .NET Framework 4.x compiler and WPF available, run `powershell -File .\build.ps1` from this directory. It creates `Arcalto.exe` and `Instalar Arcalto.exe`.

## Preview status
This is preparation for an initial public preview, not a released or signed installer. Performance gains are not guaranteed; real hardware benchmarks, distribution/security review and testing on other PCs are pending. No game artwork, trailers, personal settings or account backups are included. External storefronts and games belong to their respective owners.

## Historial / development history
See [CHANGELOG.md](CHANGELOG.md) for the real pre-publication milestones.

## Español
Arcalto reúne tus juegos en una interfaz de consola y ofrece ajustes opcionales y reversibles para preparar Windows antes de jugar. No promete aumentos de FPS sin mediciones. La publicación inicial está pendiente de revisión final. La interfaz y el instalador están actualmente en español.

## License / Licencia

Copyright (C) 2026 noobcoder77-sys.

Arcalto is distributed under the GNU General Public License, version 3 (GPL-3.0-only); see [LICENSE](LICENSE). The software is provided without warranty. Third-party games, artwork, trademarks and storefronts are not covered by this license.

## Roadmap / Próximos pasos

- Selector de idioma en el instalador y traducciones de la interfaz (español e inglés como punto de partida).
- Medición de rendimiento y consumo en equipos distintos.
- Revisión de seguridad y recuperación de ajustes de Windows antes de distribución pública.

