# Everycast

Experimental MIT-licensed Jellyfin Web extension for Safari on iPhone, iPad and Mac.
The Jellyfin server plugin adds a Cast button. A small Node service on the
receiver network speaks Cast V2 to Google's Default Media Receiver. Safari sends
commands only. Playback can continue after the dialog closes. There is no
Safari system picker, screen mirroring or native Web Sender SDK integration.

**Pre-release.** The bridge has in-memory tests. The plugin build, web shell
injection, Safari interaction, Jellyfin transcoding and physical Cast playback
need verification before production use.

## Install on a test instance

1. Target Jellyfin Server 10.11.5 with its bundled Web client. Build with the
   .NET 9 SDK using `dotnet build plugin -c Release`. Copy only
   `plugin/bin/Release/net9.0/Jellyfin.Plugin.Everycast.dll` into a new
   `Everycast_0.1.0.0` directory under the server's plugins directory.
   Restart Jellyfin. The startup filter inserts a deferred script into the
   uncompressed /web/ or /web/index.html response. It never writes to the web root.
   If a separate web server serves the shell, omit the DLL and add
   `<script defer src="/everycast/web.js"></script>` before its closing body tag.
2. On the receiver LAN, install Node 24.2+ and copy .env.example to .env.
   Set JELLYFIN_URL to the trusted internal Jellyfin URL including any base path.
   Set PUBLIC_URL to the exact HTTPS origin used by Safari, with no path.
   Use a DNS name and trusted certificate that the receiver can resolve and verify.
   Set CAST_DEVICES to a JSON object mapping names to fixed IP addresses, e.g.
   `{"Den":{"host":"192.168.1.31"}}`. Permit outbound TCP 8009 to those receivers.
   Generate MEDIA_KEY with `openssl rand -hex 32`. Put the result in .env,
   restrict the file to its owner and keep it out of Git.
3. Run `node --env-file=.env src/server.js`. Check
   `curl -fsS http://127.0.0.1:8787/health`. Alternatively build
   `docker build -t everycast:0.1.0 .` and run
   `docker run --rm --env-file .env -e HOST=0.0.0.0 -p 127.0.0.1:8787:8787 everycast:0.1.0`.
   For containers use a Jellyfin address reachable inside the container.
4. Add this location to the existing Jellyfin HTTPS nginx server and reload
   after a successful `nginx -t`. Keep the original /everycast/ prefix.
   Allow receiver GET, HEAD and OPTIONS requests without a browser login
   interstitial. Keep the service on a trusted network.

   ```nginx
   location ^~ /everycast/ {
       proxy_pass http://127.0.0.1:8787;
       proxy_http_version 1.1;
       proxy_buffering off;
       proxy_read_timeout 120s;
       access_log off;
   }
   ```

5. Reload Jellyfin Web with cached site assets cleared. Check the HTML contains
   /everycast/web.js once and the script returns JavaScript. Open a movie,
   episode or song, or start local playback. Tap the floating Cast icon.
   Choose receiver, version, audio, subtitles and quality. Press Cast. Reopen
   the dialog to pause, resume, seek, stop or apply changes. Applying changes
   reloads the media at the last receiver position and starts playback.

To remove, stop the bridge, remove the proxy location and plugin directory
(or manual script tag), restart Jellyfin and reload the web client.

## Playback scope and tradeoffs

- Video uses Jellyfin HLS with H.264 and stereo AAC. Auto requests adaptive
  streaming up to 1080p and 10 Mbps. Actual variants depend on Jellyfin.
  Fixed settings request 360p through 1080p. Music uses MP3 at 128–320 kbps.
  Maximums do not imply upscaling or support for 4K HDR and surround passthrough.
- Jellyfin burns selected subtitles into the video, including image subtitles
  where FFmpeg supports them. Enable transcoding for the test user. Font
  availability and server CPU/GPU capacity affect results. No receiver-side
  subtitle styling. The bridge itself does no encoding.
- Each media byte traverses the bridge. Budget network throughput accordingly.
  Static receiver configuration avoids multicast discovery. The server and
  Safari must use the same Jellyfin instance. Session detection depends on
  Jellyfin Web globals and user permissions. Browser fullscreen can hide the
  button. Leave fullscreen to use it.
- Individual items only. No queue handoff, automatic next episode or remote
  watch-progress reporting. Live TV depends on Jellyfin returning an open
  source. Tuner lifecycle, seeking live streams, DRM and unusual codecs
  are unverified. Long sessions require a new load after 12 hours.

## Access and operations

All signed-in users with playback permission can launch on any configured
receiver, replacing existing playback. Restrict the API at the reverse proxy
to trusted households. Commands after launch check the Jellyfin session token
against the receiver content link. The bridge forwards the token internally
and seals it with the stream URL in an expiring encrypted bearer link.
Anyone with that link can fetch the stream until expiry or token revocation.
Avoid URL logging and use TLS. Rotating MEDIA_KEY invalidates existing links.
Cast devices use self-signed TLS. For identity verification supply a trusted
uppercase colon-separated SHA-256 certificate fingerprint as the optional
`pin` alongside each host. Without it the bridge trusts the configured IP.
Use a trusted LAN. Never send admin credentials to the bridge configuration.

The service uses Node built-ins only. Use one Git revision per release, build
the DLL and container before deployment and inject configuration at runtime.
Keep staging and production on matching runtimes. Replicas share MEDIA_KEY,
device configuration and the Jellyfin backing service. No disk state or
sticky sessions are needed. Avoid concurrent commands to one receiver.
HOST and PORT control binding. Collect JSON events from stdout. SIGTERM
allows five seconds for draining. Use the same image for one-off checks,
e.g. `docker run --rm everycast:0.1.0 node --check src/server.js`.

## Verification

Run `npm test` with Node 24. The test suite uses simulated Jellyfin responses
and a simulated TLS socket. GitHub Actions also builds the plugin DLL.

Before releasing, exercise each Safari platform with a limited test account
and a dedicated receiver. Verify playback actually starts on the TV, audio
language changes on a multi-track MKV, SRT and PGS sync after seeking,
subtitles turn off, quality changes appear in Jellyfin's transcoding logs,
and local playback pauses. Test MP3, Live TV if available, phone lock,
pause/play/stop, a disconnected receiver and an unauthorized user. Confirm
Jellyfin releases the transcoder and tuner after stopping. Record receiver
firmware, Jellyfin version and Safari version with results. Redact URLs,
request headers and tokens from reports.
