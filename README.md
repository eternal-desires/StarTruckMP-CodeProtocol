# StarTruckMP-Protocol
Please report bugs & issues to the [Issues](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/issues) tab.

> [!IMPORTANT]
This port of this mod was written in part by Claude Opus 5.5 and was supervised by me (eternity). This is being actively worked on and some features may not work as intended or be nonfunctional. 


## 🎮 Gamers
For installation instructions check out the [Wiki](https://github.com/pitermcflebor/StarTruckMP/wiki/%F0%9F%8E%AE-Installation)

> [!NOTE]
> When the plugin is loaded it will try to authenticate and connect to the server.
> To change the server address, go to BepInEx config folder and modify the .cfg file.

https://github.com/user-attachments/assets/3bb23b56-a32f-426d-af84-c9c058741ef4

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
with BepInEx 6.0.0-be.794. **Clients and server must be updated together**: each protocol (5 is the current one, see above) is not compatible with older builds.

- Positions are sent in floating-origin world space. Before, trucks appeared in the wrong place once a player's floating origin shifted.
- Remote trucks and suits are interpolated between snapshots (Hermite, adaptive jitter buffer, sender timestamps on a real-time clock). Before, trucks used a physics lerp that lagged, stuttered, and froze while your own game was paused, and suits teleported on every packet.
- NPC AI components are stripped from remote trucks, so the traffic AI no longer fights the network position.
- Positions are sampled on the main thread at 20 Hz and sent only when they changed, with a 1 s heartbeat. Before, two background threads read Unity objects off the main thread and sent about 66 packets/s each, moving or not.
- Sector changes are sent to the server after every warp. Remote players are created and removed as either side changes sector, and are destroyed (not just hidden) when they leave.
- The client reconnects automatically, re-authenticating if the server restarted. Server addresses can be host names.
- The cargo type of a hitched trailer is resolved exactly (several cargo types share a display name).
- Xbox (GDK) sign-in is compiled only when `XGamingRuntime.dll` exists in the interop folder you build against, so the mod builds against the Steam version.
- `tools/StarTruckMP.TestBot`: a headless fake player for testing with one copy of the game (see the comment at the top of its `Program.cs`).

## 🌐 Server Hosting

> [!CAUTION]
> This is just a quick and dirty implementation to get the server up and running, expect bugs and crashes. This is **NOT** intended for production at this point.

1. Download latest build of the Server
2. Install [.NET 10.0 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
2. Run the `StarTruckMP.Server.exe`!

> [!NOTE]
> Check the [server hosting wiki](https://github.com/pitermcflebor/StarTruckMP/wiki/%F0%9F%8C%90-Server-hosting)

## 🚧 Developers

Anyone willing to contribute feel free to jump in!

> [!NOTE]
> Check out [the development wiki](https://github.com/pitermcflebor/StarTruckMP/wiki/%F0%9F%9A%A7-Development)

# Credits

- [JayJay34](https://github.com/JayJay34) - who started the project
- [BepInEx](https://github.com/bepinex/bepinex) - the framework that makes everything possible
- [rnnoise](https://github.com/xiph/rnnoise) - library to reduce noise on PTT
- [RNNoise.Net](https://github.com/Yellow-Dog-Man/RNNoise.Net) - api for .NET to run rnnoise
- [NWaves](https://github.com/ar1st0crat/NWaves) - library used to make DSP in .NET
- [Concentus](https://github.com/lostromb/concentus) - api for .NET to run Opus encoder/decoder
