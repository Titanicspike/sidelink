# Sidelink

Use an iPhone's cellular connection as a second internet source for a Windows 11 PC, over the USB-C cable.

**Work in progress.** Stage 1, the link between the iPhone and the PC, is ready to test. Load balancing comes next.

```
PC program -> 127.0.0.1:10800 -> sidelink.exe -> Apple USB service -> cable -> Sidelink on iPhone -> cellular
```

- `ios/` is the iPhone app: a SOCKS5 proxy whose outbound connections may only use cellular. It listens on
  the phone's loopback address, so other devices on your Wi-Fi cannot reach it.
- `windows/` is the PC side: it talks to Apple's USB service directly, so `iproxy` is not needed.

Check your carrier's terms first. Some plans limit this kind of use.

## Try stage 1

### 1. Get the builds

Open the latest successful run under **Actions > Build** and download both artifacts (you must be signed in
to GitHub). Unzip them to get `Sidelink.ipa` and `sidelink.exe`.

### 2. Install the app on the iPhone

1. Install [Sideloadly](https://sideloadly.io). If it does not see the phone, install iTunes from Apple's
   website rather than the Microsoft Store.
2. Plug in the iPhone, unlock it and tap **Trust**.
3. Drag `Sidelink.ipa` into Sideloadly, enter your Apple ID and press **Start**.
4. On the iPhone, turn on **Settings > Privacy & Security > Developer Mode** and restart when asked. The option
   appears once an app has been sideloaded.
5. Go to **Settings > General > VPN & Device Management**, tap your Apple ID and trust it.
6. Open Sidelink. **Proxy** should say *Ready* and **Cellular** should show your network type.

With a free Apple ID the app stops opening after 7 days. Install it again the same way to renew it.

### 3. Test the link

With the app open and the phone plugged in, in PowerShell:

```powershell
.\sidelink.exe doctor
```

It checks each step in turn and shows the phone's public IP next to the PC's own. To test with `curl`, leave
this running in one window:

```powershell
.\sidelink.exe forward
```

and run this in another:

```powershell
curl.exe --socks5-hostname 127.0.0.1:10800 https://www.cloudflare.com/cdn-cgi/trace
```

The `ip=` line should be your carrier's address. `.\sidelink.exe speed` measures speed and uses 25 MB of data.

## If something fails

| `doctor` says | Try |
|---|---|
| Cannot reach Apple Mobile Device Service | Install iTunes or Apple Devices, then restart the PC |
| No iPhone found over USB | Unlock the phone, tap **Trust**, or try another cable or port |
| Cannot reach the app on phone port 47080 | Open Sidelink, turn sharing on, and check that the port matches |
| It did not answer like Sidelink | Another app may be using the port. Change it in Sidelink and add `--phone-port` with the same number |
| The phone could not reach the internet over cellular | Check signal, **Cellular Data**, and that Sidelink is allowed under **Settings > Cellular** |

## Staying connected in the background

The app plays silence so that iOS keeps it running, and restarts it after interruptions such as phone calls.
iOS gives no guarantee about this. If the app was paused, it shows when and for how long. The dependable option
is to keep Sidelink open and tap **Dim screen**.

## Building

CI builds both parts. The Windows side also builds locally with the .NET 10 SDK: `dotnet test` in `windows/`.
