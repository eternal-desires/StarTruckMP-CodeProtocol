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

listener.PeerConnectedEvent += p =>
{
    Console.WriteLine("connected, sending hello");
    Send(new ProtocolHelloCmd { ClientPublicKey = ClientKeyExchange.ExportPublicKeyBytes(ecdh), Name = botName }, PacketType.ProtocolHello, DeliveryMethod.ReliableOrdered);
};
listener.PeerDisconnectedEvent += (p, i) => Console.WriteLine("disconnected: " + i.Reason);
listener.NetworkReceiveEvent += (peer, reader, ch, dm) =>
{
    var type = (PacketType)reader.GetByte();
    var raw = reader.GetRemainingBytes();
    reader.Recycle();
    if (type == PacketType.EncryptedPayload)
    {
        var plain = cipher!.Decrypt(raw);
        type = (PacketType)plain[0];
        raw = plain[1..];
    }
    switch (type)
    {
        case PacketType.ProtocolWelcome:
            netId = raw.Deserialize<ProtocolWelcomeDto>().NetId;
            cipher = new SessionCipher(ClientKeyExchange.DeriveSessionKey(ecdh, Convert.FromBase64String(auth!.ServerPublicKey!)));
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
            if (us.NetId == targetId) { sector = us.Sector; JoinSector(); }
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
    if (string.IsNullOrEmpty(sector) || joined) return;
    joined = true;
    Send(new UpdateSectorCmd { Sector = sector }, PacketType.UpdateSector, DeliveryMethod.ReliableOrdered);
    SendExterior(0);
    Console.WriteLine($"joined sector {sector}");
}

void SendExterior(int look)
{
    var e = look == 0
        ? new ExteriorDto
        {
            LiveryId = "StarTruck_Basic_10", Material = "metallic",
            Colors = [0xC0392B, 0x1F3A93, 0xF5F5F1, 0xC0392B, 0x1F3A93, 0x222222],
            HoodOrnament = "HoodOrnament_05", HoodGrill = "HoodGrill_07", HoodSensors = "HoodSensors_04",
            Exhausts = "Exhausts_05", LicensePlate = "LicensePlate_03", LicensePlateLabel = "BOT-01", WindscreenDecal = "Windscreen_Decal_03"
        }
        : new ExteriorDto
        {
            LiveryId = "StarTruck_Basic_04", Material = "metallic",
            Colors = [0x2ECC71, 0xF1C40F, 0x2ECC71, 0x2ECC71, 0xF1C40F, 0x111111],
            HoodOrnament = "HoodOrnament_09", HoodGrill = "HoodGrill_02", HoodSensors = "HoodSensors_08",
            Exhausts = "Exhausts_10", LicensePlate = "LicensePlate_20", LicensePlateLabel = "BOT-02", WindscreenDecal = ""
        };
    Send(new UpdateLiveryCmd { Livery = e.LiveryId, Exterior = e }, PacketType.UpdateLivery, DeliveryMethod.ReliableOrdered);
    Console.WriteLine($"exterior look {look}: {e.LiveryId} plate {e.LicensePlateLabel}");
}

client.Start();
server = client.Connect(new IPEndPoint(IPAddress.Parse(host), port), new ProtocolAuthenticateCmd { Token = auth!.Token! }.Serialize(PacketType.ProtocolAuthenticate));

var start = DateTime.UtcNow;
var clock = System.Diagnostics.Stopwatch.StartNew();
var last = DateTime.UtcNow;
double angle = 0;
int sent = 0;
V3? lastOut = null;
var lastDir = new V3 { Z = 1 };
while ((DateTime.UtcNow - start).TotalSeconds < seconds)
{
    client.PollEvents();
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

static string Fmt(V3 v) => $"({v.X:F1}, {v.Y:F1}, {v.Z:F1})";
static System.Text.Json.JsonSerializerOptions JsonOptions() => new() { PropertyNameCaseInsensitive = true };
