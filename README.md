# Sidelink

Use an iPhone's cellular connection as a second internet source for a Windows 11 PC, over the USB-C cable, and
balance traffic between it and your normal Ethernet or Wi-Fi.

**Status:** TCP balancing is tested on an iPhone 16 with Ethernet and the Sidelink app. UDP through the phone (app 0.2) is tested in CI and with simulated phones, not yet on a real one. Personal Hotspot over USB has not been tried yet.

```
                                  ┌─ Ethernet or Wi-Fi ──────────────────────────────────────── internet
programs ─ Sidelink tunnel ─ mihomo
                                  └─ Sidelink.exe ─ Apple USB service ─ cable ─ iPhone app ─ cellular
```

- `ios/` is the iPhone app: a proxy for TCP and UDP whose outbound traffic may only use cellular. It listens
  on the phone's loopback address, so other devices on your Wi-Fi cannot reach it.
- `windows/` is the PC side: a tray app that forwards to the phone and runs
  [mihomo](https://github.com/MetaCubeX/mihomo), which does the balancing.

Balancing works per connection. One download stays on one link and does not get faster, but several at once can
use both links together.

Check your carrier's terms first. Some plans limit this kind of use.

## Set up

### 1. Get the builds

From the [latest release](https://github.com/Titanicspike/sidelink/releases/latest), download:

- `Sidelink-Windows-<version>.zip`, the PC side. Unzip it and keep its files together in one folder.
- `Sidelink-<version>.ipa`, the iPhone app.

`SHA256SUMS.txt` on the same page has their checksums, if you want to check the downloads.

### 2. Install the app on the iPhone

1. Install [Sideloadly](https://sideloadly.io). If it does not see the phone, install iTunes from Apple's
   website rather than the Microsoft Store.
2. Plug in the iPhone, unlock it and tap **Trust**.
3. Drag the `.ipa` file into Sideloadly, enter your Apple ID and press **Start**.
4. On the iPhone, turn on **Settings > Privacy & Security > Developer Mode** and restart when asked. The option
   appears once an app has been sideloaded.
5. Go to **Settings > General > VPN & Device Management**, tap your Apple ID and trust it.
6. Open Sidelink. **Proxy** should say *Ready* and **Cellular** should show your network type.

With a free Apple ID the app stops opening after 7 days. Install it again the same way to renew it.

### 3. Run it on the PC

1. Turn off any VPN. Tailscale is fine unless it uses an exit node.
2. Start `Sidelink.exe` and accept the administrator prompt. It needs this to add its network adapter and routes.
   The program is not signed, so Windows may warn about it first.
3. Wait for both dots to light up, then press **Turn on**.

Tick **Start with Windows and turn on** to have Sidelink start in the tray and turn itself on when you sign in. It
is a Task Scheduler task named *Sidelink*, so there is no administrator prompt at sign-in.

Closing the window leaves Sidelink running in the tray. Right-click the tray icon to switch modes or exit. Turning
it off, exiting or a crash all remove the adapter and routes.

## Settings

| Setting | What it does |
|---|---|
| Balance by site | Each site stays on one connection. The safe choice for browsing |
| Balance every connection | Connections take turns. Faster for downloads; account sites still stay on the main connection |
| Main connection only / Phone only | Uses one link. Your local network always stays on the main one |
| Share | How many connections each link gets. With a 300 Mbps line and a 100 Mbps phone, try 3 to 1 |
| Sites, programs | Three lists, described below |
| Start with Windows and turn on | Starts Sidelink in the tray at sign-in and turns it on |
| iPhone through | *Sidelink app*, or *Personal Hotspot over USB* if your plan includes hotspot. With hotspot, the iPhone app is not needed |

If a link fails, new connections move to the other one within about 15 seconds. Connections already open on the
failed link are lost.

Both kinds of traffic are balanced: TCP (web pages, downloads) and UDP (QUIC, games, calls). Each UDP flow, such
as one game session, stays on one link. Your local network and Tailscale always use the main connection.

Versions of the iPhone app before 0.2 carry TCP only. With one of those, UDP uses the main connection, QUIC is
blocked while balancing so browsers fall back to TCP, and *Phone only* blocks UDP rather than send it the wrong
way. The window says *update the app to carry UDP* when this applies.

### Sites and programs

While balancing, three lists override the mode. Press **Edit…** next to *Sites, programs* to change them.

- **Download programs**: everything these programs download uses both connections, from any site and in either
  balancing mode. The built-in list has AB Download Manager (`ABDownloadManager.exe`), Free Download Manager (`fdm.exe`), aria2 (`aria2c.exe`, which Motrix also
  uses), Internet Download Manager (`IDMan.exe`) and qBittorrent. Add others by the name Task Manager shows under
  **Details**; a pasted path works too. This list comes first, so a download handed to one of these programs uses
  both links even from an account site.

- **Download sites** always use both connections, even in *Balance by site*. The built-in list covers the file
  servers of Steam (including the Steam cache in Comcast's network), Epic, GOG, Xbox, Battle.net, EA, Riot, Hugging Face, GitHub releases, PyPI, PyTorch, Docker,
  NVIDIA drivers and Windows Update.
- **Account sites** stay on the main connection, and move to the phone only while it is down. The built-in list
  covers Google and YouTube, Spotify, Discord, Netflix, Twitch, Zoom, Slack, FamilySearch, Ancestry, MyHeritage,
  Findmypast, Microsoft and Apple accounts, Meta, Reddit, X, LinkedIn, Amazon, eBay, PayPal, the Steam store,
  GitHub, ChatGPT and Claude. Add your bank and anything else you sign in to.

Each entry covers its subdomains, and the most specific entry wins. That is how Steam downloads use both links
while the Steam store stays on one. You can paste whole web addresses; Sidelink keeps just the name. Lists you have
not changed follow the built-in ones as they improve in later versions.

A download only goes faster if it opens several connections. Steam, most launchers, `hf download` and download
managers do. A browser downloads each file over one connection, so it stays on one link.

To make browser downloads use both links, hand them to a download manager. See below.

### Browser downloads with AB Download Manager

A browser fetches each file over one connection. [AB Download Manager](https://github.com/amir1376/ab-download-manager)
(free and open source) splits each file into parts, and it is on the download programs list, so the parts spread
over both links in any balancing mode.

1. Install it:

   ```powershell
   winget install amir1376.ABDownloadManager
   ```

   Or download it from the project's [releases page](https://github.com/amir1376/ab-download-manager/releases/latest).
2. Install the browser extension: [Firefox](https://addons.mozilla.org/firefox/addon/ab-download-manager/) or
   [Chrome](https://chromewebstore.google.com/detail/bbobopahenonfdgjgaleledndnnfhooj). Restart the browser
   afterwards.
3. In the app's settings, set the number of connections per download (threads) to 8 or more.
4. Still in the settings, add file types to the list it captures. It only takes over links that end in one of them,
   so a model or an iPhone app would otherwise stay in the browser. A list that covers most large downloads:

   ```
   zip rar 7z iso tar gz exe msi deb jar apk bin mp3 aac pdf mp4 3gp avi mkv wav mpeg srt safetensors gguf pt pth ckpt onnx xz bz2 zst tgz cab img vhdx msix appx ipa mov webm m4a flac opus epub
   ```

5. Download something large. Both links in the Sidelink window should show speed.

If a download is not captured, the link probably has no file type at the end (such as `/download?id=123`).
Right-click it and choose the AB Download Manager option instead. If a site's downloads fail in the app, often
because it needs you signed in, add it under *Ignored URL patterns* (for example `*drive.google.com*`) so the
browser handles it. If a download stays on one link, the server is refusing to send files in parts, which nothing
on your side can change.

Other download managers work the same way once their program name is on the list. Free Download Manager, aria2,
Internet Download Manager and qBittorrent already are.

### pip

pip downloads each file over one connection, so a large package stays on one link. `sidelink-pip.py`, next to
`Sidelink.exe`, runs pip with large files split into pieces over eight connections. Use it in place of
`python -m pip`, with the Python you want to install into:

```powershell
python sidelink-pip.py install torch
```

Everything after the script name goes to pip, so `-r requirements.txt`, `--index-url` and the rest work as usual.
It runs a small mirror on this PC and points pip at it. pip still checks every file's hash, and its cache keeps
working. Files under 8 MB come in one piece, so it helps most with large packages: a 121 MB torch wheel downloaded
in 8–9 s instead of 17–19 s with pip alone.

### Choosing the link from your own program

While Sidelink is on, two proxy ports on this PC let a program choose the link for each connection itself:

| Port | Always uses |
|---|---|
| `127.0.0.1:10801` | The main connection (Ethernet or Wi-Fi) |
| `127.0.0.1:10802` | The phone |

Each takes SOCKS5 and HTTP proxy requests. They ignore the mode and the site lists, and switching modes does not
close their connections. This helps with a site that limits speed per address: send half the downloads through each
port, and each link gets its own limit.

```python
import httpx
main = httpx.Client(proxy="socks5://127.0.0.1:10801")   # needs httpx[socks]
phone = httpx.Client(proxy="socks5://127.0.0.1:10802")
for i, url in enumerate(urls):
    client = main if i % 2 == 0 else phone
    ...
```

Use a proxy setting that sends the site name rather than its address (`socks5h://` in curl and requests; httpx does
this by default), so the link that carries the download also looks the name up. There is no failover on these
ports: if the phone drops, connections on `10802` fail instead of moving to the main link, so retry a failed file
through the other port. If another program already uses one of the ports, that port stays closed and the rest of
Sidelink works as usual.

## Check that both links are used

Choose **Balance every connection**, turn Sidelink on and run this in PowerShell:

```powershell
1..6 | % { curl.exe -s https://www.cloudflare.com/cdn-cgi/trace | sls '^ip=' }
```

You should see two kinds of address: your home line's and your carrier's. The window also shows live speed and
connections for each link. To compare the links, press **Test speed** next to one. It downloads over that link
alone for about 10 seconds, in any mode, and shows the speed it reached. A test on the phone uses cellular data, up
to a few hundred MB on a fast connection.

## If something goes wrong

| Problem | Try |
|---|---|
| iPhone: *Not plugged in* | Unlock the phone and tap **Trust**, try another cable or port, or install iTunes or Apple Devices and restart the PC |
| iPhone: *Open Sidelink on the iPhone* | Open the app, turn sharing on, and check that the port matches |
| iPhone: *update the app to carry UDP* | Install the `.ipa` from the latest release the same way as before |
| iPhone: *No cellular signal* | Check **Cellular Data**, and that Sidelink is allowed under **Settings > Cellular** |
| *no internet* next to a link | That link failed its last check. Sidelink avoids it until it recovers |
| A site keeps signing you out | Use **Balance by site** |
| It does not turn on | Close other VPN or proxy programs and try again. The message shows the cause |
| *mihomo.exe is not the expected version* | Antivirus or an update changed the file. Download the Windows zip from the latest release again |
| No internet after a crash | Restart the PC, which clears anything left behind |

`sidelink-cli.exe` tests the phone link by itself, without changing any network settings. `doctor` checks every
step from the PC to the internet, `speed` measures the phone (25 MB of data), and `forward` opens the phone's proxy
at `127.0.0.1:10800` for use with `curl --socks5-hostname`.

## Staying connected in the background

The app plays silence so that iOS keeps it running, and restarts it after interruptions such as phone calls.
iOS gives no guarantee about this. If the app was paused, it shows when and for how long. The dependable option
is to keep Sidelink open and tap **Dim screen**.

## Building

CI builds both parts on every push. Builds of commits newer than the latest release are under **Actions > Build**
(you must be signed in to GitHub to download them). The Windows side also builds locally with the .NET 10 SDK. In `windows/`, run
`.\get-mihomo.ps1` once, which downloads mihomo and checks its hash, then `dotnet test`. To try the app without the
tunnel or administrator rights, run `Sidelink.exe --no-tunnel 28974`, which opens a proxy on that port instead.

mihomo is a separate program under the GPL-3.0. See `third-party/`.
