# Everycast

Everycast adds a Google Cast button to Jellyfin Web in Safari on iPhone, iPad
and Mac. The Jellyfin server plugin discovers receivers, speaks Cast V2 and
serves media to Google's Default Media Receiver. Safari acts as the remote.
The plugin is a single DLL with embedded web controls. No Node service,
Avahi daemon, additional listening port or iOS app is required.

**Experimental.** Verify the build and try a test server before production.
The native bridge still needs physical receiver and Safari validation.
There is no Safari system picker. A remote phone sees TVs on the Jellyfin
server network, which may be different from the phone's current Wi-Fi.

## Install from the dashboard

The URLs below become available after the first successful GitHub release.
Use Jellyfin's bundled Web client, served at the site root. The default internal
Jellyfin address is http://127.0.0.1:8096. Check the networking section first
if you use a custom port, reverse proxy, container or multiple networks.

1. Open **Dashboard → Plugins → Repositories**, add **Everycast**, and
   select the matching repository URL.

   | Jellyfin server | Repository URL |
   | --- | --- |
   | 12.4 | `https://github.com/taavisalo/everycast/releases/latest/download/manifest-12.4.json` |
   | 10.11.5 | `https://github.com/taavisalo/everycast/releases/latest/download/manifest-10.11.5.json` |

2. Save and open **Catalog → Everycast → Install**. Restart Jellyfin during
   a quiet period. Check that the plugin appears in the installed list.
3. Refresh Jellyfin Web in Safari. Open a movie, episode or song, or start
   local playback. Tap the floating Cast icon, choose a TV, version, audio,
   subtitles and quality, then press Cast. Reopen to pause, resume, stop,
   seek or apply changes. Track changes reload playback at the TV position.

For a manual Linux installation, extract the matching release ZIP into
`/var/lib/jellyfin/plugins/Everycast_0.1.0.0/` or the equivalent plugins
directory for your server. Check that the Jellyfin user can read the DLL.
Use only one installation method. To uninstall, remove the plugin through
the dashboard, restart Jellyfin and reload the web client.

If migrating from the development bridge, remove any old /everycast/ proxy
override and manual script tag. Disable the old everycast.service after
migration. The new plugin serves /everycast/ directly through Jellyfin.

## Networking and configuration

Use a trusted LAN and a Jellyfin HTTPS URL the TV can resolve and reach.
Forward the original Host header and /everycast/ routes to Jellyfin. Do not
put a separate login page in front of receiver media requests. Avoid logging
media URLs. Use the same Jellyfin server for control and media requests.
The plugin does not edit the web root.

Jellyfin needs outbound TCP 8009 to the TVs. The plugin sends a multicast
DNS query to 224.0.0.251 port 5353 on active private IPv4 interfaces and
listens for unicast responses. It caches the results for 15 seconds. If
multicast is isolated by Wi-Fi, container networking or a VLAN, configure
fixed receivers reachable from Jellyfin. Discovery only accepts Cast
announcements on the local private subnet advertising port 8009.

Optional environment variables go on the Jellyfin process. Restart after
changes. For systemd use `sudo systemctl edit jellyfin` and include the
needed settings under `[Service]`. Omit values that already match defaults.

| Variable | Example | Purpose |
| --- | --- | --- |
| EVERYCAST_JELLYFIN_URL | `http://127.0.0.1:8096` | Internal API URL. Use only a trusted Jellyfin server because it receives playback tokens. |
| EVERYCAST_PUBLIC_URL | `https://media.example.org` | Require an exact Safari origin. By default the Origin authority must match Host. |
| EVERYCAST_DISCOVERY | `false` | Disable automatic discovery and use only fixed receivers. |
| EVERYCAST_DEVICES | `{"Den":"192.168.1.31"}` | Map display names to IP addresses. Optionally append # followed by the receiver certificate SHA-256 fingerprint. |

Example for a systemd override with a single receiver:

```ini
[Service]
Environment='EVERYCAST_DEVICES={"Den":"192.168.1.31"}'
Environment=EVERYCAST_DISCOVERY=false
```

All authenticated users with playback permission can launch on any listed
receiver and interrupt its current content. Only use this on a trusted
server. For shared networks, disable discovery and pin fixed receivers.
Cast TLS uses self-signed certificates. Unpinned receivers rely on LAN trust.
Control checks the session token against the media link after launch.
Encrypted bearer links allow playback for up to 12 hours and expire on
Jellyfin restart. Anyone with a link can fetch that stream while it is valid.
The process holds the protection key in memory. Load-balanced deployments
need session affinity for the TV and browser.

## Playback scope

- H.264 video with stereo AAC over HLS, with an adaptive request up to 1080p
  or fixed 360p, 480p, 720p and 1080p limits. Jellyfin determines available
  variants. Music uses MP3 at 128–320 kbps.
- Selected subtitles are burned in by Jellyfin. Enable video transcoding
  and check FFmpeg support, fonts and CPU/GPU capacity. Media bytes pass
  through Jellyfin's HTTP stack. Check bandwidth and concurrent stream limits.
- Individual items only. Remote watch progress, queues, automatic next episode,
  tuner lifecycle, HDR, DRM and surround passthrough are outside the verified
  scope. Leave iOS fullscreen to use the controls. Client integration relies
  on Jellyfin Web globals and a modern Safari release. TV firmware and
  network restrictions can prevent playback.

## Build, test and publish

Use the .NET 10 SDK with .NET 9 targeting packs. Run:

```sh
dotnet run --project test -c Release
dotnet build plugin -c Release
```

The net10.0 DLL targets Jellyfin 12.4. The net9.0 DLL targets 10.11.5.
Node 24, zip and unzip are build tools for JavaScript syntax checks and the
release catalog. There are no npm dependencies. Run `npm test` and
`npm run catalog` after building. On a disposable Linux Docker runner,
`sh linux/smoke.sh` starts Jellyfin 12.4 with the packaged DLL and checks
the web shell, embedded script and unauthenticated API rejection.

Pushes and pull requests run verification. For a release, run **Actions →
Build and test → Run workflow** on main. The publish job creates a release
and uploads both ZIPs and manifests after verification. Keep package.json
and the four-part project version aligned. Use a new version for each release.

Before shipping, verify physical playback on each Safari platform and
multiple Cast devices. Check audio switching, SRT and PGS sync after seeking,
quality changes, screen lock, recovery after TV disconnect and server cleanup
after stop. Redact URLs, headers and tokens in reports.
