# Changelog

All notable changes to SonosDesk are listed here. Versions follow [Semantic Versioning](https://semver.org/).
The section of a version is used as the text of its GitHub release.

## [Unreleased]

## [0.2.3] – 2026-12-24

### Added
- **Swear words masked in Discord (Windows):** swear words in titles, artists and station names are shown as
  *f\*\*k* in the Discord status. Only whole swear words are masked, and only in Discord. On by default; turn it
  off under *Settings → Discord*.
- **Power button on the receiver page (Windows):** switching a Pioneer receiver on or off no longer needs the
  right-click menu.
- **Quick actions and automations for receivers:** play, pause, volume steps and *Play station* now work with a
  receiver as the room, and *Pause all* includes a receiver that plays a station.

### Fixed
- **Receiver kept silent after an interruption:** when the station or the internet connection dropped, the
  receiver stayed silent. SonosDesk now connects to the station again for about a minute.
- **Emoji in a song title stopped the receiver:** titles such as "🎄 Last Christmas" ended the stream.
- **Receiver as the active device (Windows):** keyboard shortcuts in the main window, media keys, the Windows
  media overlay and the tray tooltip now follow the receiver in use. *Back* returns to it, rooms found in the
  background no longer take over from it, and it is listed when no Sonos speaker is found.
- **Starting the wrong station on a receiver (Windows):** play/pause calls the start off, and another station
  can be picked right away.
- **Coupling a receiver again** after uncoupling it had no effect while the same station kept playing.
- **Settings could be lost** when another program locked the settings file while SonosDesk was starting.
- **Automations when the clocks change:** rules between 2 and 3 a.m. were skipped in spring and ran twice in
  autumn. A new time zone is now noticed without a restart, and a failed automation shows a message.
- **Playlist favorites** no longer empty the queue when the music service refuses the playlist.
- **Volume profiles** set the other rooms too when one room is switched off.
- **Umlauts on the receiver display** for stations that send titles in the older Latin-1 encoding.
- **Station logos** are looked up again after a network failure instead of staying away for six hours, and
  addresses from the public station directory can no longer point to devices in your network.
- **Radio search (Windows):** a slow earlier search no longer replaces the results of a newer one.
- **Saving a station** that is already saved, or a 101st one, now says so instead of reporting success.
- **Mac:** the microphone no longer stays on when PC audio ends before access is granted; volume keys no longer
  jump to almost silent while the volume is unknown; long logo addresses are no longer cut off; a removed
  receiver no longer comes back.
- **Discord status with a Pioneer receiver (Windows):** the status stayed empty while a receiver played. It now
  shows song, station and picture of the receiver too, also when a silent Sonos room is selected.
- **Discord status after restarting Discord:** the status only came back with the next song. It now returns by
  itself within a minute.
- **Station named twice in Discord:** without song information, or with *SonosDesk* hidden, the station appeared
  several times. With *Show station or album* off, *Listening to …* no longer names the station either.

## [0.2.2] – 2026-12-11

### Added
- **Discord status (beta, Windows):** shows the song of the room selected in the window as *Listening to …* in
  the Discord app on the same PC. Choose the picture (cover with a small station logo, cover, station logo or
  none), what the status line says (title, title by artist on station, station on Sonos or only the station) and
  whether the station or album and the time are shown. *SonosDesk*
  only appears when hovering over the picture and links to the project page – or not at all: then Discord reads *Listening to* the station or artist instead of SonosDesk. Off by default; turn it on under
  *Settings → Discord*. Discord has to run on the PC; the status is cleared when playback stops.

### Fixed
- **Covers for artists in capitals:** stations that send the artist in capitals ("A UND B") got no cover, because
  the names were only split in lower case. Covers are now found for them too.
- **Covers for local songs:** the cover search only asked Apple's US store, which lacks many local songs such as
  German party hits. It now asks the store of your country first (from the radio country or the region of your computer)
  and the US store only when nothing matches there.
- **Missing station logos:** many station logos are listed with a plain `http://` address and were blocked. They
  are now loaded over HTTPS. Blocked image addresses no longer fill the log with warnings.
- **Playing on a Pioneer receiver:** starting a station on the receiver showed *Timeout connecting to …* although
  it started playing a moment later. The receiver needs several seconds to switch to the network input before it
  answers. A late answer is no longer an error – what counts is that the receiver fetches the stream – and an
  error shown for the receiver disappears as soon as that station plays.
- **Favorites played on the wrong device (Windows):** after the app opened on a receiver and you switched to
  *Now playing*, a click on a favorite tile still started the station on the receiver instead of the Sonos room
  shown. *Now playing* now always plays on the room it shows.
- **Exit really exits (Windows):** after *Exit* in the tray menu, SonosDesk could keep running in the background
  without a window. Cleaning up now has a time limit, and the process always ends.

## [0.2.1] – 2026-11-29

### Fixed
- **Readable menus on Windows:** the right-click menu of the station tiles in the *Favorites* card and the
  sleep timer menu showed boxes instead of text. They took over the icon font of their button; both now use the
  system font.

## [0.2.0] – 2026-11-29

### Added
- **PC audio on Sonos:** the new *PC audio* card on the start page plays an audio input of the computer on the
  selected room – what the PC plays (any playback device), a microphone, line-in or a virtual cable such as
  VB-CABLE. WAV works on every Sonos, FLAC needs about half the data. Also in the tray menu. On the Mac the
  window records the input (microphone, line-in, BlackHole); macOS asks once for the microphone permission.
  Sonos plays it with a few seconds of delay. Details: [docs/pc-audio.md](docs/pc-audio.md).
- **Flyout on the Mac:** a click on the menu bar icon opens quick controls like on Windows: now playing with
  artwork, play/pause, next/previous, volume slider, room list, favorites and *My stations*. Right click or
  Control-click opens the menu.
- ***My stations* in the favorites:** the *Favorites* card on the start page also shows the saved radio
  stations (A–Z, after the Sonos favorites, without the ones that already are a Sonos favorite). One tap plays
  the station on the selected room. Windows and Mac.
- **Covers for radio songs:** when a station sends artist and title, SonosDesk shows the cover of the song
  instead of the station logo (looked up with Apple's iTunes search; only artist and title are sent). Without a
  safe match the station logo stays. Can be turned off in *Settings → Network & discovery*. Windows and Mac.
- **Station logo from a web address:** right click a station – in *Radio* or on its tile in the *Favorites*
  card – and choose *Logo from web address …*; the picture is downloaded once and kept locally. Picking a
  file works from the favorites tile now, too. Windows and Mac.
- **Language choice in the installer:** Windows Setup always asks for the language (preselected: the Windows
  language) and SonosDesk starts in it after a fresh install. The Electron installer (NSIS) asks as well.

### Fixed
- **Receivers in the Windows flyout:** the room picker lists the receivers next to the Sonos rooms, and the
  flyout shows the one used last – a receiver with its station, play/stop, volume and mute. Play/pause and
  volume shortcuts in the flyout act on it, too.
- The receiver used last is selected again after a restart (Windows and Mac); before, SonosDesk always
  started on the Sonos room.
- After *Search again* the selection no longer jumps to the first room while the room list is rebuilt; the
  picked room stays selected (Mac) or comes back as soon as it is found again (Windows).
- **Favorite tiles in line (Windows):** a tile with a two-line name no longer pushes the other tiles of its row
  half a line down.

## [0.1.1] – 2026-10-20

### Added
- **SonosDesk for macOS** (Apple Silicon and Intel, macOS 12 or newer): an Electron app with rooms, now playing,
  favorites, queue, sound, grouping, radio and *My stations*, receivers, speaker info and settings, plus a menu
  bar icon. It runs `SonosDesk.Server`, a local .NET service built from the same code as the Windows app.
  The Mac app is not notarized yet (first start: *System Settings → Privacy & Security → Open Anyway*).
- **Pioneer AV receivers (VSX)** appear in the room list next to the Sonos rooms and work like them:
  now playing, play/stop, volume 0–100, mute, sound (listening mode, bass/treble), "My stations" to tap and play.
  Add a receiver via right-click on the room list → *Add receiver (Pioneer) by IP address* (with network search).
- **Internet radio on the receiver** through its network player (UPnP/DLNA). The front display shows
  "Station - via SonosDesk", alternating every 10 seconds with the current song.
- **Coupling with Sonos:** group the receiver with a Sonos room like rooms are grouped. When the room plays
  internet radio, the receiver plays the same station and follows start/stop (a delay of a few seconds is normal).
- **Speaker info** (right-click → *Info*) for receivers: IP address, host name, model, software version, control port.
- Volume profiles and quick actions can include receivers; volume changes fade like on Sonos.
- The rescan status shows how many Sonos devices, other media players (DMR) and other UPnP devices were found.
- "My stations" can be renamed and deleted.

### Notes
- SonosDesk has to keep running while the receiver plays a stream (it relays the stream). Allow SonosDesk for
  private networks in the Windows firewall.
- Spotify, the queue, TV and line-in of a Sonos room cannot be passed on to the receiver.

## [0.1.0] – 2026-10-18

First public release.

### Highlights
- **Installer** for Windows 10/11 (per user, no administrator rights) with Start menu entry, optional
  desktop icon and "Start with Windows"; a portable single-file `.exe` is available as well.
- **Automatic discovery** of Sonos speakers via SSDP on all network adapters, with manual IP addresses
  for VPN, guest Wi-Fi and VLAN setups.
- **Playback:** play/pause, next/previous, seek, shuffle, repeat, crossfade, cover, title and artist –
  also for music started with **Spotify Connect**.
- **Volume** per room and group, mute, **volume profiles that fade smoothly** (duration adjustable).
- **Rooms and groups:** group with one click, group composer, colored **areas**, **party mode**,
  precise targets (whole group, single speaker, Ctrl multi-selection).
- **Queue** (play from a track, remove, clear), **sleep timer**, **sound per room** (bass, treble,
  loudness, night sound and speech enhancement on soundbars).
- **Speaker info:** right-click a speaker → *Info* shows IP address, host name, model, software and
  hardware version, MAC address and serial number.
- **Internet radio** from the open Radio Browser directory, *My stations* with folders, custom logos
  and own stream URLs; the current song is shown instead of stream names.
- **Windows integration:** tray icon with flyout and menu, media keys and Windows media overlay, global
  hotkeys, quick actions and schedules, light/dark theme, 8 languages.
- **Update hint:** SonosDesk checks GitHub for a newer release on start (can be switched off).

### Known limitations
- State is polled; UPnP event subscriptions are planned.
- No music library browsing or alarms yet.
- The Sonos Control API (cloud) backend is experimental and offers fewer features than the local backend.
