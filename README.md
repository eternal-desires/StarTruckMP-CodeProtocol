# StarTruckMP-Protocol
Please report bugs & issues to the [Issues](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/issues) tab.

> [!IMPORTANT]
This port of this mod was written in part by Claude Opus 5.5 and was supervised by me (eternity). This is being actively worked on and some features may not work as intended or be nonfunctional. 


## 🎮 Gamers
For installation instructions check out the [Wiki](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/wiki/Installation)

> [!NOTE]
> Press **F1** in the game to join or host a server. You don't have to edit any files for that.
> To join your last server automatically whenever you load a save, set `AutoConnect` to `true` in `BepInEx/config/StarTruckMP.Client.cfg`.

https://github.com/user-attachments/assets/3bb23b56-a32f-426d-af84-c9c058741ef4

## 🌬️ "Second Wind" update (protocol 8)

Fixes for what the first session with real players turned up.

- **Visiting another truck**: the airlock was a trap. The door buttons and the airlock lever now work aboard another truck, so you can walk into the cabin and leave again without anyone's help. **J** also works everywhere in there: at the airlock it lets you out, anywhere else it takes you back to your own truck.
- **Air during a visit**: the suit kept using up its own air, so a visitor suffocated after about five minutes. Aboard another truck you now breathe the air in there.
- **Dying during the tutorial**: the game then starts over from the beginning. In a session you now wake up in your own truck instead, with your truck, trailer and job as they were. After the tutorial, the game tows you to a recovery bay as usual; if you died during a visit, that visit ends first.
- **Waypoints**: after the game window had been minimized, the mod's overlay could swallow every mouse click, on the map too. It lets clicks through again. The game also gets its keyboard and mouse back more reliably after you close the chat or the F1 menu.
- **Invisible trucks**: at the start of a new game, before the first NPC truck had shown up, other players' trucks were missing.

Only players need this update. It plays together with "Breaker One-Nine", but everyone who wants the fixes has to install it.

## 📻 "Breaker One-Nine" update (protocol 8)

Voice chat, over the CB radio and face to face.

- **CB radio**: hold **H** (`RadioKey`) to talk to everyone on the server, whatever sector they are in. Or do it properly: take the CB handset in your truck and hold its talk button (right mouse button). You hear others from the radio on the dashboard, or in your helmet while you are outside. Transmissions from another sector come with some static.
- **Talking nearby**: hold **V** (`NearbyKey`) and players within about 50 m hear you from where you are, quieter the further away they are. A truck's hull muffles voices, so it is clearest when you sit in the same cabin or both float outside. With "Open mic" you don't have to hold a key.
- **Who is talking** is listed on the right side of the screen, and their name tag turns green. You also see when your own microphone is sending.
- **Voice tab** in the F1 menu: microphone, its volume and a level meter, "Hear yourself" to test it, noise removal, radio and nearby volume, and mute and volume for each player.
- **Your microphone** is only open while you talk or test it (and closes 30 seconds later), or while "Open mic" is on and someone is in your sector. Voices travel encrypted to the server, which passes them on without storing them.
- **Rules**: hosts have switches for voice chat and for whether the radio reaches every sector. Dedicated servers have `VoiceChat`, `RadioAcrossSectors` and `VoiceRange` (in metres) in `server.json`. They can be changed while the server is running.
- **Fixed**: both directions of a connection used the same encryption key and could use the same nonces, which weakens the encryption. Each direction now has its own. This works from protocol 8 on, so older clients still connect the old way.

Update the server first or together with the clients. Protocol 5 to 7 clients can still join. They can use the radio with their handset, but don't hear or send voices nearby.

## 🤝 "Open Airlock" update (protocol 7)

One key does it all: **J** (`ActionKey`). When there is something to do, a line at the bottom of the screen says what it does. Questions from other players are answered with **Y** or **N** (`AcceptKey`, `DeclineKey`).

- **Visit other trucks**: float up to another truck's hatch, press J and wait for the driver to let you in. You go through the airlock and can walk around in the cabin while they drive. The door buttons work in there, too, and you breathe the air of their truck. The airlock lever, or J in the airlock, takes you back out with the speed of their truck; J anywhere else in the cabin takes you straight back to your own truck. Leaving never needs permission. Hosts can send visitors back in the Players tab.
- **Tow other trucks**: from the driver's seat, with another truck within about 55 m behind you, J asks to take it on your maglock. It hangs behind you like a trailer until one of you presses J again, docks, or warps. Both trucks have to be undocked and without trailers. The towed player can walk around in the meantime.
- **Trade loose cargo**: what you drop in space can be seen and picked up by everyone in the sector. While someone is aboard, the same goes for what lies around in that truck. Boxes keep their contents, and items keep their condition, charge and fill level. Whoever picks an item up owns it: it leaves the other player's game and save. If two players grab the same item, the first one gets it. Story items are never shared, and salvage only after someone has picked it up and dropped it.
- **Animated characters**: other players are now shown in their own suit, walking, floating or sitting at the wheel, looking where they look, with the item they carry in their hand.
- **Permissions**: the Players tab has "Visitors in your truck" and "Others towing your truck": Ask me (the default), Always or Never.

A visit or tow ends when either player warps or leaves the server; a visitor is then put back in the driver's seat of their own truck. Items that belong to someone else never end up in your save.

Known limits: all trucks have the same cabin layout, so aboard another truck you see your own cabin's interior rather than the host's decoration and controls. Apart from the doors and the airlock you can't use anything in it, and you can't drive it. Stowed items (in racks, slots and sockets) aren't shared, only loose ones.

Update the server first or together with the clients. Protocol 5 and 6 clients can still join; they see the old figure and don't get visits, tows or trading.

## 🔒 "Iron Manifest" update (protocol 6)

- **Security**: MessagePack, the library that reads all network data, goes from 3.1.4 to 3.1.13. That closes 13 known security issues (3 of them rated high), most of which let bad data crash or overload a server or game.
- **Fixed**: crash damage was random. The same 15 m/s head-on crash could take anything from 1% to over 80% of the hull, because another truck's solid body could move several times faster than the truck itself for a moment, mostly when the game stuttered. It now moves at the speed the other player reports: that crash takes about 20-30%, a head-on at 40 m/s about 50-65%. Trailers are steered the same way.

It plays together with "Phantom Fender" and "Chrome Chatter". Each game works out the damage of its own truck, so every player needs the update to get the crash fix.

## 👻 "Phantom Fender" update (protocol 6)

- **Truck collisions**, chosen by the server (off by default): with collisions on, trucks and trailers can hit each other, with the push and hull damage you get from hitting something as heavy as your own truck. Each game works out the crash for its own truck, so with a slow connection the two players may see a hit slightly differently. A truck only turns solid once it is clear of yours, so nobody gets thrown aside by someone who appears on top of them, and a docked truck can't be hit.
- **Ghost mode**, chosen by the server (on by default): near a collection zone, drop-off zone or docking bay, another truck that comes within about 25 m of yours turns into a see-through ghost you can drive through, and turns solid again once you are apart. With collisions off, ghosts are only a look.
- **Changing the rules**: hosts have both switches in the F1 menu. Dedicated servers have `Collisions` and `GhostMode` in `server.json`. Both can be changed while the server is running; players get the new rules at once and a chat message says what changed.
- **Fixed**: other players' trailers were solid even though trucks weren't: they could push your truck, and got caught on stations.

Update the server first or together with the clients. Protocol 5 ("Chrome Chatter") clients can still join a protocol 6 server; they just don't get collisions or ghost mode.

## 🚚 "Chrome Chatter" update (protocol 5)

- **Text chat**: press **T** in a save while connected (`ChatKey` in the config). Enter sends, Esc cancels. Messages stay on screen for a few seconds; joins and leaves are announced. The server limits each player to 5 messages every 5 seconds and 200 characters per message.
- **Truck exteriors**: other players' trucks now use the player truck model with their own livery, paint finish and colours, hood ornament, grill, sensors, exhausts, licence plate (with its text) and windscreen decal. Changes made in the garage show up for everyone within a second.

Protocol 5 is not compatible with protocol 4: update the clients and the server together.

## 🎮 Multiplayer menu (protocol 4)

Press **F1** in game (title screen or a loaded save) to open the multiplayer menu. The key can be changed with `MenuKey` in `BepInEx/config/StarTruckMP.Client.cfg`.

- **Join a server**: enter its address and port. If you are on the title screen, you join as soon as you load a save. The mod reconnects by itself if the connection drops, and when you go back to the title screen it leaves and rejoins once you load a save again.
- **Host a server**: starts the dedicated server bundled with the plugin (`plugins/StarTruckMP/server`, no .NET install needed) and joins it. Its settings and certificate are kept in `BepInEx/config/StarTruckMP-server`. Players on your network use your LAN address shown in the menu; players over the internet need your public IP, with TCP and UDP of the port forwarded to your PC. The server closes with the game.
- **Players** tab: who is online, which sector they are in or how far away they are, and what they haul.
- **Name tags** above other players and their trucks (can be turned off in the Players tab or with `ShowNameTags`).
- **Your name**: your Steam name unless you set one in the menu.

While the menu is open the game doesn't receive your keyboard and mouse, so you can type without driving.

**Certificates:** servers use a self-signed certificate. The first time you join a server its certificate is remembered (`BepInEx/config/StarTruckMP.knownservers`); if it changes later, the join is refused until you press "Forget certificate". `IgnoreSslValidation = true` turns this check off.

**Cargo sync:** every hitched trailer is synced (cargo type, livery and condition), including multi-trailers. NPC truck models carry up to 3 trailers, so longer multi-trailers are shown with 3.

## 🔧 December 2026 update (protocol 3)

Rebuilt and tested against the current Steam build of Star Trucker (build 26864670, Unity 2021.3.44)
with BepInEx 6.0.0-be.794. **Clients and server must be updated together**: each protocol up to 5 is not compatible with older builds (8 is the current one, see above).

- Positions are sent in floating-origin world space. Before, trucks appeared in the wrong place once a player's floating origin shifted.
- Remote trucks and suits are interpolated between snapshots (Hermite, adaptive jitter buffer, sender timestamps on a real-time clock). Before, trucks used a physics lerp that lagged, stuttered, and froze while your own game was paused, and suits teleported on every packet.
- NPC AI components are stripped from remote trucks, so the traffic AI no longer fights the network position.
- Positions are sampled on the main thread at 20 Hz and sent only when they changed, with a 1 s heartbeat. Before, two background threads read Unity objects off the main thread and sent about 66 packets/s each, moving or not.
- Sector changes are sent to the server after every warp. Remote players are created and removed as either side changes sector, and are destroyed (not just hidden) when they leave.
- The client reconnects automatically, re-authenticating if the server restarted. Server addresses can be host names.
- The cargo type of a hitched trailer is resolved exactly (several cargo types share a display name).
- Xbox (GDK) sign-in is compiled only when `XGamingRuntime.dll` exists in the interop folder you build against, so the mod builds against the Steam version.
- `tools/StarTruckMP.TestBot`: a headless fake player for testing with one copy of the game (see the comment at the top of its `Program.cs`). With `BOT_CONTROL` it goes exactly where a text file tells it to, for testing collisions, ghost mode, visits, tows and trading. It can also say WAV files on the radio or nearby and record what it hears.

## 🌐 Server Hosting

> [!CAUTION]
> This is just a quick and dirty implementation to get the server up and running, expect bugs and crashes. This is **NOT** intended for production at this point.

To host while you play, press **F1** in the game. You only need these steps for a dedicated server, which runs without the game:

1. Download the zip with `server-win-x64` or `server-linux-x64` in its name from the [Releases](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/releases) page and unzip it
2. Install the runtimes from the [.NET 10 page](https://dotnet.microsoft.com/download/dotnet/10.0). On Windows you need both the **.NET Runtime** and the **ASP.NET Core Runtime**; on Linux the ASP.NET Core package brings both
3. Run `StarTruckMP.Server.exe` on Windows, or `dotnet StarTruckMP.Server.dll` in the server's folder on Linux

> [!NOTE]
> Check the [server hosting wiki](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/wiki/Hosting-a-server)

## 🚧 Developers

Anyone willing to contribute feel free to jump in!

> [!NOTE]
> Check out [the development wiki](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/wiki/Development)

# Credits

- [JayJay34](https://github.com/JayJay34) - who started the project
- [BepInEx](https://github.com/bepinex/bepinex) - the framework that makes everything possible
- [rnnoise](https://github.com/xiph/rnnoise) - library to reduce noise on PTT
- [RNNoise.Net](https://github.com/Yellow-Dog-Man/RNNoise.Net) - api for .NET to run rnnoise
- [NWaves](https://github.com/ar1st0crat/NWaves) - library used to make DSP in .NET
- [Concentus](https://github.com/lostromb/concentus) - api for .NET to run Opus encoder/decoder
