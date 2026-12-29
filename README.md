# Everycast

Everycast adds a Google Cast button to Jellyfin Web. Install the plugin on
your Jellyfin server. You don't need a companion app or a separate service.

**Experimental** — Playback on physical Cast devices is still unverified.

## Which TVs can I use?

| Where the TV is | What to use |
| --- | --- |
| On your current Wi-Fi, including at a hotel | Chrome on desktop or Android over HTTPS |
| On your Jellyfin server's network | Jellyfin Web in Chrome or Safari, including Safari on iPhone and iPad |

**On iPhone and iPad**, Everycast can only find TVs on the server's network.
If your server is at home, you won't see a hotel TV.

## Install

Use the Jellyfin Web client bundled with your server, hosted at the site
root (for example, `https://media.example.org`).

1. In **Dashboard → Plugins → Repositories**, add **Everycast** using the
   URL for your Jellyfin version. These URLs work once the first
   [release](https://github.com/taavisalo/everycast/releases) is published.

   | Jellyfin | Repository URL |
   | --- | --- |
   | 12.4 | `https://github.com/taavisalo/everycast/releases/latest/download/manifest-12.4.json` |
   | 10.11.5 | `https://github.com/taavisalo/everycast/releases/latest/download/manifest-10.11.5.json` |

2. Save, then open **Catalog → Everycast → Install**.
3. Restart Jellyfin and refresh Jellyfin Web.

If you already have the ZIP for your Jellyfin version, you can skip the
catalog. Extract it into an `Everycast` folder inside Jellyfin's plugins
directory, then restart Jellyfin and refresh the page.

Any user with playback permission can interrupt playback on TVs listed by
the server. Only enable Everycast if you trust those users.

## Cast

Open a movie, episode, or song in Jellyfin Web and tap the **Cast** icon.

- **Nearby TV** — Select **Choose on this Wi-Fi…**, press **Cast**, then
  pick the TV in Chrome. Use Chrome's media controls during playback.
- **Server network TV** — Select the TV by name and press **Cast**.
  Tap the Cast icon again to control playback or change audio, subtitles,
  or quality.

## If casting doesn't work

- **Hotel TV missing?** Join the hotel's TV Wi-Fi and follow any pairing
  instructions on the TV. Some guest networks block device discovery.
- **TV connects but won't play?** The TV must be able to open your Jellyfin
  URL. When traveling, use a public HTTPS address that works outside your
  home network.
- **Custom server port?** Set `EVERYCAST_JELLYFIN_URL` to Jellyfin's internal
  address (default `http://127.0.0.1:8096`) and restart Jellyfin.
- **Reverse proxy?** Forward the original `Host` header and `/everycast/`
  requests to Jellyfin. Keep stream URLs private. Anyone with a link can
  play that stream for up to 12 hours.
