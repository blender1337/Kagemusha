# Kagemusha VPN Client (v3.0.0)

Нативный Windows-клиент на WPF (.NET 8) поверх ядра `sing-box` со встроенным `zapret-discord-youtube`, умной диагностикой сети, поддержкой мультипротокольности и автоматическими обновлениями через GitHub Releases.

---

## Основные возможности

- **Мультипротокольность (7 протоколов):** `VLESS` (включая Reality/Vision), `VMess`, `Trojan`, `Shadowsocks`, `Hysteria2`, `TUIC`, `WireGuard` (+ импорт из Clash YAML и `.conf`).
- **Несколько провайдеров (подписок):** переключение между подписками, обновление всех провайдеров одной кнопкой, изоляция узлов по провайдерам, передача HWID-заголовков (`x-hwid`).
- **Импорт профилей из других VPN-клиентов на ПК:** автопоиск конфигураций и подписок `v2rayN`, `Nekoray / Nekobox / Throne`, `Hiddify`, `Clash Verge / FlClash`, `AmneziaVPN`, а также импорт из `.json`, `.yaml`, `.conf`, `.txt`.
- **Встроенный zapret (`winws.exe`):** независимое управление, автоподбор оптимальной стратегии, Game Filter, IPSet Filter и автоматическое исключение IP VPN-серверов (`--ipset-exclude`).
- **Режимы работы и маршрутизация:** `TUN` (`gVisor` / `System` / `Mixed`) и `System Proxy`, режимы `Whitelist` / `Blacklist` / `Global`, правила по `.exe` процессам, доменам, `geosite`, IP/CIDR, готовые пресеты (YouTube, Discord, Telegram, AI, Игры) и 1-клик правила из монитора активных соединений.
- **Сетевая защита и автоматизация:**
  - `Kill Switch` на базе Windows Firewall + кнопка **Network Doctor («Починить интернет»)** для аварийного сброса прокси, правил Firewall, зависших процессов и DNS-кэша.
  - `Watchdog + Auto-Failover` — проверка реального прохождения HTTPS-трафика и автопереключение на резервный узел при сбое.
  - `Captive Portal Detection` (пропуск Kill Switch на публичном Wi-Fi до авторизации) и профили по Wi-Fi сетям (`SSID`).
  - `Anti-Abuse` фильтр — маршрутизация BitTorrent-трафика напрямую мимо VPN.
  - Опциональный `DNS-щит (DoH)` и цепочка выхода через `WARP / WireGuard (Outbound Chaining)`.
  - Индикатор возможных конфликтов рядом с кнопкой подключения (`WinDivert`, права администратора, античиты, `Allow LAN`).
- **Автообновление и локализация:** встроенное обновление самого `Kagemusha`, ядра `sing-box` и баз `zapret` с проверкой SHA-256; мгновенное переключение интерфейса `RU / EN` с автоопределением языка Windows.

---

## Установка и запуск

Скачайте готовую сборку на странице [Releases](https://github.com/blender1337/Kagemusha/releases):
- `Kagemusha-Setup.exe` — установщик Windows (включает .NET 8 Desktop Runtime, не требует дополнительных компонентов, поддерживает обновление поверх установленной версии без потери настроек).
- `Kagemusha-Portable.zip` — портативная версия.
- `sha256sum.txt` — контрольные суммы для проверки целостности файлов.

---

## Сборка из исходников

Требования: **.NET 8 SDK (Windows)** и `sing-box.exe` в папке `core/`.

```powershell
# Поместить sing-box.exe (windows-amd64) и libcronet.dll в D:\codes\Kagemusha\core\
dotnet build Kagemusha.csproj -c Release

# Сборка Portable-версии
dotnet publish Kagemusha.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o dist/Kagemusha-Portable

# Сборка инсталлятора (после упаковки dist/Kagemusha-Portable.zip -> Installer/payload.zip)
dotnet publish Installer/KagemushaSetup.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/setup-out
```

---

## Лицензия

Распространяется под лицензией [MIT](LICENSE).
