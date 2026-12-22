// StarTruckMP test bot: joins a server as a fake Steam player and drives a truck in a circle
// next to the first real player it sees, so remote-truck rendering can be tested with one game copy.
// Usage: StarTruckMP.TestBot [host] [port] [seconds] [radius] [speed m/s] [mode: circle|convoy]
// convoy: drives 45 m ahead of the followed player, weaving side to side.
// Add "hop" as 7th arg to leave the sector after 15 s and come back after 25 s (tests sector changes).
// Needs a server without SteamWebApiKey set (dev mode accepts any ticket).
// Environment: BOT_NAME sets the player name. BOT_CARGO=id1,id2 (cargo catalogue ids) makes the bot
// cycle its cargo every 20 s: nothing, one trailer, the same trailer at 60% condition, then two trailers.
// The bot's truck has a custom exterior (paint, colours, parts, plate "BOT-01"); BOT_EXTERIOR=cycle swaps it
// with a second look every 30 s. It answers chat messages from players with "copy that: <message>".
// BOT_CONTROL=<file>: instead of driving, the bot does what the file says (reread whenever it changes), to test
// collisions and ghost mode. Lines: "pos x y z", "rot x y z w", "vel x y z" (world space, metres per second; it
// drives on in a straight line), "stop <seconds>" (stands still after that time), "cargo id1,id2" ("cargo" = none),
// "look 0" or "look 1" (which exterior it shows).
//   Its character: "pose walk|seat|space|hidden own|lead|world x y z yaw" (in its own truck, in the followed player's
//   truck or in world space), "pace <metres> <m/s>" (walks to and fro), "head <yaw> <pitch>", "hold <item id>".
//   "tow x y z yaw [player]": keeps saying where the followed (or that) player's truck is behind it (after an accepted tow).
// <file>.do: things to do once, whenever that file changes: "ask|accept|decline|end board|tow [player]",
//   "auto board|tow" (says yes to every question from now on), "drop own|lead|world x y z <item id>[,<packed id>...]",
//   "take <number>|last", "withdraw <number>|last", "chat <text>",
//   "say radio|nearby|old <file.wav> [loss=percent] [jitter=ms] [repeat=n]" (48 kHz, 16 bit, mono; old = like protocol 7).
// BOT_VOICE=<path prefix>: writes what it hears to <prefix>-<player>-<channel>-<number>.wav.
// BOT_SECTOR=<scene name>: stays in that sector instead of following a player, so bots can meet without the game.
// BOT_PROTOCOL=<n>: claims to be an older version, and then doesn't use anything newer.
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using LiteNetLib;
using StarTruckMP.Client.Crypto;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Cmd.Api;
using StarTruckMP.Shared.Dto;
using StarTruckMP.Shared.Dto.Api;
using V3 = StarTruckMP.Shared.Vector3;
using Q = StarTruckMP.Shared.Quaternion;

var host = args.Length > 0 ? args[0] : "127.0.0.1";
var port = args.Length > 1 ? int.Parse(args[1]) : 7777;
var seconds = args.Length > 2 ? double.Parse(args[2]) : 120;
var radius = args.Length > 3 ? float.Parse(args[3]) : 60f;
var speed = args.Length > 4 ? float.Parse(args[4]) : 25f;
var convoy = args.Length > 5 && args[5] == "convoy";
var hop = args.Length > 6 && args[6] == "hop";
var hopState = 0;
var botName = Environment.GetEnvironmentVariable("BOT_NAME") ?? "Test Bot";
var cycleExterior = Environment.GetEnvironmentVariable("BOT_EXTERIOR") == "cycle";
var exteriorLook = 0;
var nextExteriorSwap = 30.0;
var cargoIds = (Environment.GetEnvironmentVariable("BOT_CARGO") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
var cargoStep = -1;
var controlFile = Environment.GetEnvironmentVariable("BOT_CONTROL");
DateTime controlStamp = default, controlStart = default;
V3 controlPos = default, controlVel = default;
var controlRot = new Q { W = 1 };
var controlStop = double.MaxValue;
string? controlCargo = null;
var protocol = ushort.Parse(Environment.GetEnvironmentVariable("BOT_PROTOCOL") ?? NetProtocol.CurrentVersion.ToString());
DateTime doStamp = default;
var clock = System.Diagnostics.Stopwatch.StartNew();
PlayerPoseCmd? pose = null;
float paceLength = 0, paceSpeed = 0, poseYaw = 0;
DateTime poseStart = default;
TowPositionCmd? tow = null;
var autoAccept = new HashSet<RequestKind>();
var itemIds = new List<int>();
var poseCount = 0;
var towCount = 0;

var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
var auth = await (await http.PostAsJsonAsync($"https://{host}:{port}/api/auth/steam",
    new SteamAuthCmd { SteamId = 76561190000000000UL + (ulong)Random.Shared.Next(1, 999999), Ticket = "deadbeef" }))
    .Content.ReadFromJsonAsync<TicketAuthenticationDto>(JsonOptions());
Console.WriteLine($"auth token={auth?.Token}");

using var ecdh = ClientKeyExchange.GenerateEphemeralKeyPair();
SessionCipher? cipher = null;
bool joined = false;
int netId = -1;
string? sector = null;
int? targetId = null;
V3? anchor = null;
V3 lead = default, leadVel = default; Q leadRot = new Q { W = 1 }; DateTime leadTime = default;

var listener = new EventBasedNetListener();
var client = new NetManager(listener);
NetPeer? server = null;

void Send<T>(T data, PacketType type, DeliveryMethod dm)
{
    var plain = data.Serialize(type);
    if (cipher is null) { server!.Send(plain, dm); return; }
    var enc = cipher.Encrypt(plain);
    var frame = new byte[enc.Length + 1];
    frame[0] = (byte)PacketType.EncryptedPayload;
    enc.CopyTo(frame, 1);
    server!.Send(frame, dm);
}

var voiceBot = new VoiceBot(v => Send(v, PacketType.VoiceFrame, DeliveryMethod.Unreliable), SendOldVoice, Environment.GetEnvironmentVariable("BOT_VOICE"));

void SendOldVoice(byte[] opus)
{
    var enc = cipher!.Encrypt([(byte)PacketType.Voice, .. opus]);
    server!.Send([(byte)PacketType.EncryptedPayload, .. enc], DeliveryMethod.Unreliable);
}

listener.PeerConnectedEvent += p =>
{
    Console.WriteLine("connected, sending hello");
    Send(new ProtocolHelloCmd { ProtocolVersion = protocol, ClientPublicKey = ClientKeyExchange.ExportPublicKeyBytes(ecdh), Name = botName }, PacketType.ProtocolHello, DeliveryMethod.ReliableOrdered);
};
listener.PeerDisconnectedEvent += (p, i) => Console.WriteLine("disconnected: " + i.Reason);
listener.NetworkReceiveEvent += (peer, reader, ch, dm) =>
{
    var type = (PacketType)reader.GetByte();
    var raw = reader.GetRemainingBytes();
    reader.Recycle();
    if (type == PacketType.EncryptedPayload)
    {
        if (cipher is null) return; // a position can overtake the welcome; the game drops these too
        var plain = cipher.Decrypt(raw);
        type = (PacketType)plain[0];
        raw = plain[1..];
    }
    switch (type)
    {
        case PacketType.ProtocolWelcome:
            netId = raw.Deserialize<ProtocolWelcomeDto>().NetId;
            cipher = new SessionCipher(ClientKeyExchange.DeriveSessionKey(ecdh, Convert.FromBase64String(auth!.ServerPublicKey!)), protocol >= NetProtocol.NonceDirectionVersion);
            Console.WriteLine($"welcome netId={netId}");
            break;
        case PacketType.SyncPlayers:
            foreach (var s in raw.Deserialize<SyncPlayersDto>().Players) Seen(s.NetId, s.Sector, s.Truck.Position);
            break;
        case PacketType.PlayerConnected:
            var snap = raw.Deserialize<PlayerSnapshotDto>();
            Seen(snap.NetId, snap.Sector, snap.Truck.Position);
            break;
        case PacketType.UpdateSector:
            var us = raw.Deserialize<UpdateSectorDto>();
            if (us.NetId == targetId && us.Sector != sector) { sector = us.Sector; joined = false; JoinSector(); }
            break;
        case PacketType.UpdatePosition:
            var up = raw.Deserialize<UpdatePositionDto>();
            if (up.NetId == targetId && up.IsTruck)
            {
                if (anchor is null) Console.WriteLine($"anchor at {Fmt(up.Position)}");
                if (leadTime != default)
                {
                    var gap = (float)(DateTime.UtcNow - leadTime).TotalSeconds;
                    var ex = new V3 { X = lead.X + leadVel.X * gap, Y = lead.Y + leadVel.Y * gap, Z = lead.Z + leadVel.Z * gap };
                    var err = MathF.Sqrt(MathF.Pow(up.Position.X - ex.X, 2) + MathF.Pow(up.Position.Y - ex.Y, 2) + MathF.Pow(up.Position.Z - ex.Z, 2));
                    if (err > 5) Console.WriteLine($"lead jump {err:F1} m after {gap * 1000:F0} ms: {Fmt(lead)} -> {Fmt(up.Position)}");
                }
                anchor ??= up.Position;
                lead = up.Position; leadVel = up.Velocity; leadRot = up.Rotation; leadTime = DateTime.UtcNow;
            }
            break;
        case PacketType.ServerRules:
            var rules = raw.Deserialize<ServerRulesDto>();
            Console.WriteLine($"rules: collisions={rules.Collisions} ghostMode={rules.GhostMode} voice={rules.VoiceChat} radioAcrossSectors={rules.RadioAcrossSectors} range={rules.VoiceRange}");
            break;
        case PacketType.Voice:
            voiceBot.Hear(raw.Deserialize<VoiceDto>());
            break;
        case PacketType.PlayerPose:
            var pp = raw.Deserialize<PlayerPoseDto>();
            if (++poseCount % 40 == 1)
                Console.WriteLine($"pose of {pp.NetId}: {pp.Pose.State} in {pp.Pose.Vehicle} at {Fmt(pp.Pose.Position)} vel {Fmt(pp.Pose.Velocity)} look {pp.Pose.LookYaw:F0}/{pp.Pose.LookPitch:F0} holds '{pp.Pose.HeldItem}'");
            break;
        case PacketType.TowPosition:
            var tp = raw.Deserialize<TowPositionDto>();
            if (++towCount % 40 == 1) Console.WriteLine($"{tp.Tower} tows {tp.Position.Target} at {Fmt(tp.Position.Position)}");
            break;
        case PacketType.PlayerRequest:
            var pr = raw.Deserialize<PlayerRequestDto>();
            Console.WriteLine($"request: {pr.Action} {pr.Kind} from {pr.From}");
            if (pr.Action == RequestAction.Ask && autoAccept.Contains(pr.Kind)) Request(pr.Kind, RequestAction.Accept, pr.From);
            break;
        case PacketType.SharedItem:
            var si = raw.Deserialize<SharedItemDto>();
            if (si.Event == ItemEvent.Added) itemIds.Add(si.ItemId);
            Console.WriteLine($"item {si.ItemId} {si.Event} by {si.By} owner {si.Owner} {(si.Place is { } sp ? $"in {sp.Vehicle} at {Fmt(sp.Position)} vel {Fmt(sp.Velocity)}" : "")} {(si.Item is { } it ? Describe(it) : "")}");
            break;
        case PacketType.Chat:
            var chat = raw.Deserialize<ChatDto>();
            Console.WriteLine(chat.System ? $"[chat] * {chat.Text}" : $"[chat] {chat.Name}: {chat.Text}");
            if (!chat.System && chat.NetId != netId)
                Send(new ChatCmd { Text = "copy that: " + chat.Text }, PacketType.Chat, DeliveryMethod.ReliableOrdered);
            break;
        default:
            Console.WriteLine($"<- {type} ({raw.Length} bytes)");
            break;
    }
};

void Seen(int id, string? sec, V3 truckPos)
{
    if (id == netId || targetId is not null) return;
    targetId = id;
    sector = sec;
    if (truckPos.X != 0 || truckPos.Y != 0 || truckPos.Z != 0) anchor = truckPos;
    Console.WriteLine($"following player {id} in sector '{sec}'");
    JoinSector();
}

void JoinSector()
{
    sector = Environment.GetEnvironmentVariable("BOT_SECTOR") ?? sector;
    if (string.IsNullOrEmpty(sector) || joined) return;
    joined = true;
    Send(new UpdateSectorCmd { Sector = sector }, PacketType.UpdateSector, DeliveryMethod.ReliableOrdered);
    SendExterior(0);
    Console.WriteLine($"joined sector {sector}");
}

void Request(RequestKind kind, RequestAction action, int target)
{
    Send(new PlayerRequestCmd { Kind = kind, Action = action, Target = target }, PacketType.PlayerRequest, DeliveryMethod.ReliableOrdered);
    Console.WriteLine($"-> {action} {kind} to {target}");
}

int Vehicle(string name) => name switch { "own" => netId, "lead" => targetId ?? -1, _ => -1 };

void ReadActions()
{
    var file = controlFile + ".do";
    var stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : default;
    if (stamp == doStamp || stamp == default) return;
    string[] lines;
    try { lines = File.ReadAllLines(file); }
    catch (IOException) { return; }
    doStamp = stamp;
    foreach (var line in lines)
    {
        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 2) continue;
        float F(int i) => float.Parse(p[i], CultureInfo.InvariantCulture);
        RequestKind Kind() => p[1] == "tow" ? RequestKind.Tow : RequestKind.Board;
        int Other() => p.Length > 2 ? int.Parse(p[2]) : targetId ?? -1;
        int Number() => p[1] == "last" ? itemIds.LastOrDefault() : int.Parse(p[1]);
        Console.WriteLine($"do: {line}");
        switch (p[0])
        {
            case "ask": Request(Kind(), RequestAction.Ask, Other()); break;
            case "accept": Request(Kind(), RequestAction.Accept, Other()); break;
            case "decline": Request(Kind(), RequestAction.Decline, Other()); break;
            case "end": Request(Kind(), RequestAction.End, Other()); break;
            case "auto": autoAccept.Add(Kind()); break;
            case "say": voiceBot.Say(p); break;
            case "chat": Send(new ChatCmd { Text = string.Join(' ', p[1..]) }, PacketType.Chat, DeliveryMethod.ReliableOrdered); break;
            case "take": Send(new SharedItemCmd { Action = ItemAction.Take, ItemId = Number() }, PacketType.SharedItem, DeliveryMethod.ReliableOrdered); break;
            case "withdraw": Send(new SharedItemCmd { Action = ItemAction.Withdraw, ItemId = Number() }, PacketType.SharedItem, DeliveryMethod.ReliableOrdered); break;
            case "drop":
                var ids = p[5].Split(',');
                Send(new SharedItemCmd
                {
                    Action = ItemAction.Drop, Key = 1000 + itemIds.Count,
                    Place = new ItemPlaceDto { Vehicle = Vehicle(p[1]), Position = new V3 { X = F(2), Y = F(3), Z = F(4) }, Rotation = new Q { W = 1 } },
                    Item = new ItemDto
                    {
                        Id = ids[0], HitPoints = -1, PowerPoints = -1, FillAmount = -1, UsesLeft = -1, Temperature = float.NaN,
                        Contents = ids.Skip(1).Select((id, n) => new PackedItemDto { Cells = [n], Item = new ItemDto { Id = id, HitPoints = -1, PowerPoints = -1, FillAmount = -1, UsesLeft = -1, Temperature = float.NaN } }).ToArray()
                    }
                }, PacketType.SharedItem, DeliveryMethod.ReliableOrdered);
                break;
        }
    }
}

void SendPose(DateTime now)
{
    if (protocol < NetProtocol.InteractionVersion) return;
    if (tow is not null)
    {
        tow.Time = clock.Elapsed.TotalSeconds;
        Send(tow, PacketType.TowPosition, DeliveryMethod.Unreliable);
    }
    if (pose is null) return;
    var yaw = poseYaw * MathF.PI / 180f;
    var at = pose.Position;
    var vel = new V3();
    if (paceLength > 0)
    {
        var way = (float)(now - poseStart).TotalSeconds * paceSpeed % (2 * paceLength);
        var back = way > paceLength;
        var along = back ? 2 * paceLength - way : way;
        at = new V3 { X = at.X + MathF.Sin(yaw) * along, Y = at.Y, Z = at.Z + MathF.Cos(yaw) * along };
        var v = back ? -paceSpeed : paceSpeed;
        vel = new V3 { X = MathF.Sin(yaw) * v, Z = MathF.Cos(yaw) * v };
        if (back) yaw += MathF.PI;
    }
    Send(new PlayerPoseCmd
    {
        Time = clock.Elapsed.TotalSeconds, State = pose.State, Vehicle = pose.Vehicle, Position = at, Velocity = vel,
        Rotation = new Q { Y = MathF.Sin(yaw / 2), W = MathF.Cos(yaw / 2) }, LookYaw = pose.LookYaw, LookPitch = pose.LookPitch, HeldItem = pose.HeldItem
    }, PacketType.PlayerPose, DeliveryMethod.Unreliable);
}

void ReadControl(DateTime now)
{
    var stamp = File.Exists(controlFile) ? File.GetLastWriteTimeUtc(controlFile!) : default;
    if (stamp == controlStamp || stamp == default) return;
    string[] lines;
    try { lines = File.ReadAllLines(controlFile!); }
    catch (IOException) { return; } // still being written, try again on the next pass
    controlStamp = stamp;
    controlVel = default;
    controlRot = new Q { W = 1 };
    controlStop = double.MaxValue;
    pose = null;
    tow = null;
    paceLength = 0;
    foreach (var line in lines)
    {
        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 0) continue;
        float F(int i) => float.Parse(p[i], CultureInfo.InvariantCulture);
        switch (p[0])
        {
            case "pos": controlPos = new V3 { X = F(1), Y = F(2), Z = F(3) }; controlStart = now; break;
            case "vel": controlVel = new V3 { X = F(1), Y = F(2), Z = F(3) }; break;
            case "rot": controlRot = new Q { X = F(1), Y = F(2), Z = F(3), W = F(4) }; break;
            case "stop": controlStop = F(1); break;
            case "pose":
                pose = new PlayerPoseCmd
                {
                    State = p[1] switch { "walk" => PoseState.Walking, "seat" => PoseState.Seated, "space" => PoseState.SpaceWalk, _ => PoseState.Hidden },
                    Vehicle = Vehicle(p[2]), Position = new V3 { X = F(3), Y = F(4), Z = F(5) }
                };
                poseYaw = F(6);
                poseStart = now;
                break;
            case "pace": paceLength = F(1); paceSpeed = F(2); break;
            case "head": pose!.LookYaw = F(1); pose.LookPitch = F(2); break;
            case "hold": pose!.HeldItem = p.Length > 1 ? p[1] : ""; break;
            case "tow":
                var towYaw = F(4) * MathF.PI / 360f;
                tow = new TowPositionCmd { Target = p.Length > 5 ? int.Parse(p[5]) : targetId ?? -1, Position = new V3 { X = F(1), Y = F(2), Z = F(3) }, Rotation = new Q { Y = MathF.Sin(towYaw), W = MathF.Cos(towYaw) } };
                break;
            case "look": SendExterior((int)F(1)); break;
            case "cargo":
                var ids = p.Length > 1 ? p[1] : "";
                if (ids == controlCargo) break;
                controlCargo = ids;
                var boxes = ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => new ContainerDto { CargoTypeId = id }).ToArray();
                Send(new UpdateTrailerCmd { TrailerCount = boxes.Length, CargoTypeId = boxes.FirstOrDefault()?.CargoTypeId, Containers = boxes },
                    PacketType.UpdateTrailer, DeliveryMethod.ReliableOrdered);
                break;
        }
    }
    Console.WriteLine($"control: {string.Join(" | ", lines)}");
}

void SendExterior(int look)
{
    var e = look == 0
        ? new ExteriorDto
        {
            LiveryId = "StarTruck_Basic_10", Material = "metallic",
            Colors = [0xC0392B, 0x1F3A93, 0xF5F5F1, 0xC0392B, 0x1F3A93, 0x222222],
            HoodOrnament = "HoodOrnament_05", HoodGrill = "HoodGrill_07", HoodSensors = "HoodSensors_04",
            Exhausts = "Exhausts_05", LicensePlate = "LicensePlate_03", LicensePlateLabel = "BOT-01", WindscreenDecal = "Windscreen_Decal_03",
            SpaceSuit = "SpaceSuit_05"
        }
        : new ExteriorDto
        {
            LiveryId = "StarTruck_Basic_04", Material = "metallic",
            Colors = [0x2ECC71, 0xF1C40F, 0x2ECC71, 0x2ECC71, 0xF1C40F, 0x111111],
            HoodOrnament = "HoodOrnament_09", HoodGrill = "HoodGrill_02", HoodSensors = "HoodSensors_08",
            Exhausts = "Exhausts_10", LicensePlate = "LicensePlate_20", LicensePlateLabel = "BOT-02", WindscreenDecal = "",
            SpaceSuit = "SpaceSuit_23"
        };
    Send(new UpdateLiveryCmd { Livery = e.LiveryId, Exterior = e }, PacketType.UpdateLivery, DeliveryMethod.ReliableOrdered);
    Console.WriteLine($"exterior look {look}: {e.LiveryId} plate {e.LicensePlateLabel}");
}

client.Start();
server = client.Connect(new IPEndPoint(IPAddress.Parse(host), port), new ProtocolAuthenticateCmd { Token = auth!.Token! }.Serialize(PacketType.ProtocolAuthenticate));

var start = DateTime.UtcNow;
var last = DateTime.UtcNow;
double angle = 0;
int sent = 0;
V3? lastOut = null;
var lastDir = new V3 { Z = 1 };
while ((DateTime.UtcNow - start).TotalSeconds < seconds)
{
    client.PollEvents();
    voiceBot.Tick();
    var now = DateTime.UtcNow;
    var elapsed = (now - start).TotalSeconds;
    if (cycleExterior && joined && elapsed >= nextExteriorSwap) { nextExteriorSwap += 30; exteriorLook ^= 1; SendExterior(exteriorLook); }
    if (hop && joined && hopState == 0 && elapsed > 15) { hopState = 1; Send(new UpdateSectorCmd { Sector = "Sector_Elsewhere" }, PacketType.UpdateSector, DeliveryMethod.ReliableOrdered); Console.WriteLine("hopped to another sector"); }
    if (joined && cargoIds.Length > 0 && (int)(elapsed / 20) % 4 != cargoStep)
    {
        cargoStep = (int)(elapsed / 20) % 4;
        var containers = cargoStep switch
        {
            0 => Array.Empty<ContainerDto>(),
            1 => [new ContainerDto { CargoTypeId = cargoIds[0] }],
            2 => [new ContainerDto { CargoTypeId = cargoIds[0], Condition = 0.6f }],
            _ => [new ContainerDto { CargoTypeId = cargoIds[0], Condition = 0.6f }, new ContainerDto { CargoTypeId = cargoIds[^1] }]
        };
        Send(new UpdateTrailerCmd { TrailerCount = containers.Length, CargoTypeId = containers.FirstOrDefault()?.CargoTypeId, Containers = containers },
            PacketType.UpdateTrailer, DeliveryMethod.ReliableOrdered);
        Console.WriteLine($"cargo: {containers.Length} trailer(s)");
    }
    if (hop && hopState == 1 && elapsed > 25) { hopState = 2; Send(new UpdateSectorCmd { Sector = sector }, PacketType.UpdateSector, DeliveryMethod.ReliableOrdered); Console.WriteLine("hopped back to " + sector); }
    if (joined && controlFile is not null)
    {
        ReadControl(now);
        ReadActions();
        if (controlStart != default && (now - last).TotalMilliseconds >= 50)
        {
            last = now;
            var t = (now - controlStart).TotalSeconds;
            var moving = t < controlStop;
            var s = (float)Math.Min(t, controlStop);
            Send(new UpdatePositionCmd
            {
                Position = new V3 { X = controlPos.X + controlVel.X * s, Y = controlPos.Y + controlVel.Y * s, Z = controlPos.Z + controlVel.Z * s },
                Rotation = controlRot, Velocity = moving ? controlVel : new V3(), AngVel = new V3(), IsTruck = true, InSeat = true,
                Time = clock.Elapsed.TotalSeconds
            }, PacketType.UpdatePosition, DeliveryMethod.Unreliable);
            SendPose(now);
        }
        Thread.Sleep(5);
        continue;
    }
    if (joined && anchor is { } a && (now - last).TotalMilliseconds >= 50)
    {
        var dt = (now - last).TotalSeconds;
        last = now;
        angle += speed / radius * dt;
        if (convoy && leadTime != default)
        {
            var since = (float)(now - leadTime).TotalSeconds;
            var p = new V3 { X = lead.X + leadVel.X * since, Y = lead.Y + leadVel.Y * since, Z = lead.Z + leadVel.Z * since };
            var spd = MathF.Sqrt(leadVel.X * leadVel.X + leadVel.Y * leadVel.Y + leadVel.Z * leadVel.Z);
            if (spd > 2f) lastDir = new V3 { X = leadVel.X / spd, Y = leadVel.Y / spd, Z = leadVel.Z / spd };
            var dir = lastDir; // keep the last heading when the leader slows down
            var right = new V3 { X = dir.Z, Y = 0, Z = -dir.X };
            var weave = 10f * MathF.Sin((float)angle);
            var weaveVel = 10f * MathF.Cos((float)angle) * (float)(speed / radius);
            var cp = new V3 { X = p.X + dir.X * 45 + right.X * weave, Y = p.Y + 4, Z = p.Z + dir.Z * 45 + right.Z * weave };
            var cv = new V3 { X = leadVel.X + right.X * weaveVel, Y = leadVel.Y, Z = leadVel.Z + right.Z * weaveVel };
            if (lastOut is { } lo)
            {
                var j = MathF.Sqrt(MathF.Pow(cp.X - lo.X, 2) + MathF.Pow(cp.Y - lo.Y, 2) + MathF.Pow(cp.Z - lo.Z, 2));
                if (j > 5) Console.WriteLine($"own output jump {j:F1} m (lead speed {spd:F1} m/s)");
            }
            lastOut = cp;
            Send(new UpdatePositionCmd { Position = cp, Rotation = leadRot, Velocity = cv, AngVel = new V3(), IsTruck = true, Time = clock.Elapsed.TotalSeconds }, PacketType.UpdatePosition, DeliveryMethod.Unreliable);
            if (++sent % 100 == 0) Console.WriteLine($"sent {sent} positions, truck at {Fmt(cp)}");
            Thread.Sleep(5);
            continue;
        }
        var pos = new V3 { X = a.X + radius * (float)Math.Cos(angle), Y = a.Y + 10, Z = a.Z + radius * (float)Math.Sin(angle) };
        var vel = new V3 { X = -speed * (float)Math.Sin(angle), Y = 0, Z = speed * (float)Math.Cos(angle) };
        // face along the velocity: yaw around Y
        var yaw = Math.Atan2(vel.X, vel.Z);
        var rot = new Q { X = 0, Y = (float)Math.Sin(yaw / 2), Z = 0, W = (float)Math.Cos(yaw / 2) };
        Send(new UpdatePositionCmd { Position = pos, Rotation = rot, Velocity = vel, AngVel = new V3(), IsTruck = true, Time = clock.Elapsed.TotalSeconds }, PacketType.UpdatePosition, DeliveryMethod.Unreliable);
        // the suit stands still next to the anchor
        if (sent % 20 == 0)
            Send(new UpdatePositionCmd { Position = new V3 { X = a.X + 8, Y = a.Y + 2, Z = a.Z }, Rotation = new Q { W = 1 }, Velocity = new V3(), AngVel = new V3(), IsTruck = false, Time = clock.Elapsed.TotalSeconds }, PacketType.UpdatePosition, DeliveryMethod.Unreliable);
        if (++sent % 100 == 0) Console.WriteLine($"sent {sent} positions, truck at {Fmt(pos)}");
    }
    Thread.Sleep(5);
}
client.Stop();
Console.WriteLine("done");

static string Describe(ItemDto i) => $"{i.Id} hp{i.HitPoints} pp{i.PowerPoints} fill{i.FillAmount} uses{i.UsesLeft}" + (i.Contents.Length > 0 ? $" [{string.Join(", ", i.Contents.Select(c => $"{Describe(c.Item)} @{string.Join("+", c.Cells)}"))}]" : "");
static string Fmt(V3 v) => $"({v.X:F1}, {v.Y:F1}, {v.Z:F1})";
static System.Text.Json.JsonSerializerOptions JsonOptions() => new() { PropertyNameCaseInsensitive = true };
