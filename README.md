# VolKnob: control Spotify volume with your keyboard knob

**VolKnob** is a tiny Windows tray app that makes the **volume knob (rotary encoder) on your keyboard control only Spotify**.
Turn the knob to change Spotify's volume and press it to mute or unmute Spotify. Your system volume and other apps (games, Discord, browser) stay where they are.

Spotify is the default, but in a small dark settings window you can point the knob at **any apps in the Windows volume mixer** (Discord, a browser, a game) or at the master volume, even **several at once**.

[![build](https://github.com/unp1uggedd/VolKnob/actions/workflows/build.yml/badge.svg)](https://github.com/unp1uggedd/VolKnob/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/unp1uggedd/VolKnob)](https://github.com/unp1uggedd/VolKnob/releases/latest)
![platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-blue)
![license](https://img.shields.io/github/license/unp1uggedd/VolKnob)

**[⬇ Download VolKnob.exe](https://github.com/unp1uggedd/VolKnob/releases/latest)** (about 500 KB)

## Features

- **Pick what the knob controls.** The VolKnob window lists Spotify, the Windows master volume and every app
  that is in the Windows volume mixer right now, with live volume levels. Tick one or more: each knob click
  moves all ticked apps by the same step, and a press mutes or unmutes them together.
  Untick everything and the knob works exactly as your keyboard intends.
  If you have several keyboards with knobs, each one can control different apps.
- **Desktop shortcut.** On first start VolKnob puts a shortcut on the desktop that opens this window
  (also: left-click the tray icon). You can turn it off in the tray menu.
- **The master volume stays put.** On some Windows builds Windows handles the knob itself, so no app can
  intercept it. VolKnob then puts the master volume straight back (the Windows volume pop-up may flash briefly).
- **Moves the slider inside Spotify.** With Spotify Premium it uses the official Spotify Web API, so the
  volume slider in the Spotify app itself moves.
- **Works without Premium too.** It falls back to Spotify's slider in the Windows volume mixer, which
  needs no account or internet.
- **Detects your keyboard automatically.** It works out which device the knob is on and leaves volume
  keys from other devices (headset buttons, a second keyboard, media keys) working as usual.
- **Lightweight.** About 0% CPU when idle and no polling while the window is closed. It only wakes up when you
  touch the knob.
- Dark, animated window and tray menu: volume step (1–10%), pause, start with Windows, desktop shortcut.
- **Automatic updates.** VolKnob checks GitHub Releases at startup and every 6 hours, downloads the new
  `VolKnob.exe`, verifies its SHA-256 and restarts itself. You can turn this off or check manually in the tray menu.
- English and Russian interface, picked automatically from your Windows display language
  (override with the environment variable `VOLKNOB_LANG=en` or `ru`).

Works with any keyboard or macro pad whose knob sends the standard Volume Up / Volume Down / Mute keys,
for example **AULA F75**, Keychron (Q/V/K Pro series), GMMK, Akko, Epomaker, Royal Kludge, Womier, Logitech G915 /
G815 volume rollers, and custom QMK / VIA / VIAL keyboards with an encoder.

## How it works

1. A low-level keyboard hook catches Volume Up / Volume Down / Mute before Windows acts on them.
2. Raw Input reports **which device** sent the key. The first device you turn the knob on is
   remembered as "the knob" (by its USB VID:PID).
3. Input from the knob goes to Spotify. Input from any other device is passed through to Windows
   unchanged.

| Mode | What changes | Requirements |
|---|---|---|
| **Inside Spotify** (Web API) | the volume slider in the Spotify app | Spotify Premium + your own Client ID (see below) |
| **Windows mixer** | Spotify's slider in the Windows volume mixer | nothing, works out of the box |

In "Inside Spotify" mode VolKnob automatically falls back to the Windows mixer when the API is unavailable,
for example offline, without Premium, or when nothing is playing.

## Installation

1. Install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) if you don't have it.
   Windows will offer to download it on first launch.
2. Download `VolKnob.exe` from [Releases](https://github.com/unp1uggedd/VolKnob/releases/latest) and run it.
3. Turn the knob. VolKnob finds it and it starts controlling Spotify.
4. To control another app instead, open VolKnob (desktop shortcut or tray icon) and click that app in the list.
5. Optional: enable **Start with Windows** in the window or the tray menu.

> If your knob switches between modes (e.g. backlight / volume), put it in volume mode first.
> On the AULA F75, hold the knob pressed for about 5 seconds.

## Connecting Spotify (move the in-app slider)

The Spotify Web API needs a developer Client ID, so every user creates their own free app (about 2 minutes):

1. Open the [Spotify Developer Dashboard](https://developer.spotify.com/dashboard) and click **Create app**.
2. Use any name and description. Add the Redirect URI `http://127.0.0.1:47823/callback`,
   tick **Web API** and save.
3. Copy the **Client ID**.
4. In the VolKnob tray menu choose **Connect Spotify…**, paste the Client ID and log in to Spotify in your browser.

VolKnob uses OAuth with PKCE, so no client secret is needed. The refresh token is stored in
`%APPDATA%\VolKnob\settings.json`, encrypted with Windows DPAPI for your user account.

### "Spotify is unavailable in this country"

Spotify's Web API refuses requests from IP addresses in countries where Spotify is not officially available,
even if the Spotify app itself works for you through a VPN. VolKnob then keeps working through the
**Windows mixer** and shows a hint. To make the in-app slider move:

- turn on your VPN for all apps (or add `VolKnob.exe` to the VPN's app list / split tunneling), **or**
- open **Proxy for Spotify API…** in the tray menu and enter your VPN client's local proxy,
  e.g. `socks5://127.0.0.1:10808` or `http://127.0.0.1:10809` (v2rayN, Hiddify, Clash, NekoRay…).
  Only VolKnob's requests to Spotify go through it.

## Notes and limitations

- The knob is identified by the device that sends the volume keys. Windows cannot tell the knob apart from
  dedicated volume keys on the same keyboard, so those also control the chosen app.
- An app only appears in the list while it has an audio session in the Windows mixer (usually after it
  has played a sound). A chosen app stays in the list when it is closed and works again when it plays.
- In Web API mode there is a small delay (about 0.1–0.3 s) because requests go through Spotify's servers.
  Fast spins are merged into fewer requests.
- The Web API has no mute command. Muting sets the volume to 0 and the next press restores the previous level.
- While VolKnob runs and something is ticked, the knob no longer changes the system volume. Tick
  "Windows volume", untick everything, or use **Pause** in the tray menu.
- The knob's backlight / volume mode is switched on the keyboard itself (on the AULA F75: hold the knob
  for about 5 seconds). VolKnob can't switch it.
- Some strict anti-cheat systems may complain about any app that uses a keyboard hook. If a game refuses to start,
  exit VolKnob for that session.
- Logs: `%APPDATA%\VolKnob\log.txt`.

## Build from source

Requires the .NET 8 SDK.

```powershell
dotnet publish src/VolKnob -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## FAQ

**How do I make my keyboard volume knob control only Spotify?**
Run VolKnob and turn the knob once. From then on the knob changes Spotify's volume only.

**Can I change Spotify volume without focusing the Spotify window?**
Yes. VolKnob works in the background, including in fullscreen games.

**Does it work with Spotify Free?**
Yes, through the Windows volume mixer. Moving the slider inside the Spotify app requires Premium, because that is
a Spotify Web API restriction.

**I get "HTTP 403 Spotify is unavailable in this country".**
See [the section above](#spotify-is-unavailable-in-this-country): use a VPN for VolKnob or set a proxy.
Until then the knob still works through the Windows mixer.

**Does it work with Discord, YouTube or other apps?**
Not yet. It is built for Spotify.

---

VolKnob is an independent project and is not affiliated with, endorsed by, or sponsored by Spotify AB.
"Spotify" is a trademark of Spotify AB.

## License

[MIT](LICENSE)
