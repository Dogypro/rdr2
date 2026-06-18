using System;
using System.IO;
using System.Text;

namespace RDR2Coop.Net
{
    // ---------------------------------------------------------------------
    //  Wire protocol
    // ---------------------------------------------------------------------
    //  Every datagram begins with a fixed header so the receiver can route
    //  it without guessing. We keep everything little-endian via BinaryWriter
    //  and pack by hand so we never depend on platform struct layout.
    //
    //  Layout of the header (11 bytes):
    //    [0]      byte   protocol magic  (sanity / version gate)
    //    [1]      byte   PacketType
    //    [2..5]   uint   SenderId        (0 = not-yet-assigned / server)
    //    [6..9]   uint   Sequence        (per-sender, monotonically rising)
    //    [10..17] long   TimestampMs     (sender clock, for interpolation)
    //
    //  Bodies follow the header and are type-specific (see Read/Write below).
    // ---------------------------------------------------------------------

    public enum PacketType : byte
    {
        // Session / control
        JoinRequest   = 1,   // client -> host : "let me in", carries display name
        JoinAccept    = 2,   // host -> client : assigns the client an id
        JoinReject    = 3,   // host -> client : full / version mismatch
        Disconnect    = 4,   // either way     : graceful leave
        KeepAlive     = 5,   // either way     : NAT keep-open + liveness

        // High-frequency gameplay
        PlayerState   = 10,  // owner -> peers : transform + vitals + pose
        WorldState    = 11,  // host  -> peers : time + weather (+ optional flags)
        Chat          = 12,  // either way     : simple text line
        MissionState  = 13,  // host  -> peers : "host entered/left a story mission"
        ScriptedSequenceState = 14, // host -> peers : cutscene / scripted-fade state

        // Co-op enemies (synced shootouts)
        EnemyState = 15, // host  -> peers : one enemy's transform + vitals
        EnemyHit   = 16, // client -> host : "my player damaged enemy N for X"

        // Ambient-world mirroring (suppress/scrub/recreate experiment)
        AmbientPedState = 17, // host -> peers : one ambient ped's model + transform
                              // Dead=true here means "this ambient ped is gone,
                              // delete its puppet" (it left the host's radius or
                              // despawned), NOT necessarily that it was killed.
    }

    // A single snapshot of one player. This is the hot packet; it is sent
    // many times per second so we keep it deliberately small.
    public struct PlayerStateData
    {
        public uint   Id;            // who this snapshot describes
        public float  X, Y, Z;       // world position
        public float  Heading;       // yaw in degrees
        public float  VX, VY, VZ;    // velocity (used to extrapolate between packets)
        public int    Health;
        public int    MaxHealth;
        public uint   ModelHash;     // ped model so peers can spawn the right ghost
        public uint   WeaponHash;    // currently held weapon
        public byte   MoveState;     // 0 idle, 1 walk, 2 run, 3 sprint  (see MoveState enum)
        public bool   OnMount;       // riding a horse?
        public uint   MountModelHash;// which horse model
        public bool   IsAiming;
        public bool   IsRagdoll;     // knocked down / dead-ish, mirror as ragdoll
        public bool   IsDead;
    }

    public enum MoveState : byte { Idle = 0, Walk = 1, Run = 2, Sprint = 3 }

    // One synced enemy (co-op shootouts). Host-owned; broadcast at a low rate.
    public struct EnemyStateData
    {
        public uint  Id;
        public float X, Y, Z;
        public float Heading;
        public int   Health;
        public int   MaxHealth;
        public bool  Dead;
    }

    // One ambient ped mirrored from the host to the clients. Carries the model
    // hash (clients must spawn the *same* townsperson model) plus transform and
    // vitals. Sent for the host's nearby ambient peds a few times a second.
    public struct AmbientPedData
    {
        public uint  Id;         // stable id the host assigns per ambient ped
        public uint  ModelHash;  // which ped model to recreate on the client
        public float X, Y, Z;
        public float Heading;
        public int   Health;
        public bool  Dead;       // true => puppet should be removed on clients
    }

    public static class Protocol
    {
        // First byte of every datagram. Lets us reject random/other-app
        // traffic on our UDP port instantly. Bump it if you change the
        // wire format so old and new clients refuse to talk.
        public const byte   MagicByte = 0xC0;
        public const ushort Version   = 1;
    }

    // Lightweight builder/parser. One instance is cheap; we new them per send.
    public sealed class PacketWriter : IDisposable
    {
        private readonly MemoryStream _ms;
        private readonly BinaryWriter _bw;

        public PacketWriter(PacketType type, uint senderId, uint sequence)
        {
            _ms = new MemoryStream(64);
            _bw = new BinaryWriter(_ms, Encoding.UTF8, leaveOpen: true);
            _bw.Write(Protocol.MagicByte);            // header
            _bw.Write((byte)type);
            _bw.Write(senderId);
            _bw.Write(sequence);
            _bw.Write(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        public void Write(float v)  => _bw.Write(v);
        public void Write(int v)    => _bw.Write(v);
        public void Write(uint v)   => _bw.Write(v);
        public void Write(byte v)   => _bw.Write(v);
        public void Write(bool v)   => _bw.Write(v);

        public void Write(string s)
        {
            // length-prefixed UTF-8, capped to keep packets bounded
            if (s == null) s = string.Empty;
            if (s.Length > 64) s = s.Substring(0, 64);
            var bytes = Encoding.UTF8.GetBytes(s);
            _bw.Write((ushort)bytes.Length);
            _bw.Write(bytes);
        }

        public void WritePlayerState(in PlayerStateData p)
        {
            Write(p.Id);
            Write(p.X); Write(p.Y); Write(p.Z);
            Write(p.Heading);
            Write(p.VX); Write(p.VY); Write(p.VZ);
            Write(p.Health); Write(p.MaxHealth);
            Write(p.ModelHash);
            Write(p.WeaponHash);
            Write(p.MoveState);
            Write(p.OnMount);
            Write(p.MountModelHash);
            Write(p.IsAiming);
            Write(p.IsRagdoll);
            Write(p.IsDead);
        }

        public byte[] ToArray()
        {
            _bw.Flush();
            return _ms.ToArray();
        }

        public void WriteEnemyState(in EnemyStateData e)
        {
            Write(e.Id);
            Write(e.X); Write(e.Y); Write(e.Z);
            Write(e.Heading);
            Write(e.Health); Write(e.MaxHealth);
            Write(e.Dead);
        }

        public void WriteAmbientPed(in AmbientPedData a)
        {
            Write(a.Id);
            Write(a.ModelHash);
            Write(a.X); Write(a.Y); Write(a.Z);
            Write(a.Heading);
            Write(a.Health);
            Write(a.Dead);
        }

        public void Dispose()
        {
            _bw.Dispose();
            _ms.Dispose();
        }
    }

    // Parses a received datagram. Construct it, check IsValid, switch on Type.
    public sealed class PacketReader
    {
        private readonly BinaryReader _br;
        private readonly MemoryStream _ms;

        public bool        IsValid    { get; }
        public PacketType  Type       { get; }
        public uint        SenderId   { get; }
        public uint        Sequence   { get; }
        public long        TimestampMs{ get; }

        public PacketReader(byte[] data, int length)
        {
            _ms = new MemoryStream(data, 0, length, writable: false);
            _br = new BinaryReader(_ms, Encoding.UTF8);

            // A valid packet is at least the header size; bail out cleanly
            // on anything malformed rather than throwing into the recv loop.
            if (length < 18) { IsValid = false; return; }

            byte magic = _br.ReadByte();
            if (magic != Protocol.MagicByte) { IsValid = false; return; }

            Type        = (PacketType)_br.ReadByte();
            SenderId    = _br.ReadUInt32();
            Sequence    = _br.ReadUInt32();
            TimestampMs = _br.ReadInt64();
            IsValid     = true;
        }

        public float  ReadFloat() => _br.ReadSingle();
        public int    ReadInt()   => _br.ReadInt32();
        public uint   ReadUInt()  => _br.ReadUInt32();
        public byte   ReadByte()  => _br.ReadByte();
        public bool   ReadBool()  => _br.ReadBoolean();

        public string ReadString()
        {
            ushort len = _br.ReadUInt16();
            if (len == 0) return string.Empty;
            var bytes = _br.ReadBytes(len);
            return Encoding.UTF8.GetString(bytes);
        }

        public PlayerStateData ReadPlayerState()
        {
            return new PlayerStateData
            {
                Id             = ReadUInt(),
                X = ReadFloat(), Y = ReadFloat(), Z = ReadFloat(),
                Heading        = ReadFloat(),
                VX = ReadFloat(), VY = ReadFloat(), VZ = ReadFloat(),
                Health         = ReadInt(),
                MaxHealth      = ReadInt(),
                ModelHash      = ReadUInt(),
                WeaponHash     = ReadUInt(),
                MoveState      = ReadByte(),
                OnMount        = ReadBool(),
                MountModelHash = ReadUInt(),
                IsAiming       = ReadBool(),
                IsRagdoll      = ReadBool(),
                IsDead         = ReadBool(),
            };
        }

        public EnemyStateData ReadEnemyState()
        {
            return new EnemyStateData
            {
                Id        = ReadUInt(),
                X = ReadFloat(), Y = ReadFloat(), Z = ReadFloat(),
                Heading   = ReadFloat(),
                Health    = ReadInt(),
                MaxHealth = ReadInt(),
                Dead      = ReadBool(),
            };
        }

        public AmbientPedData ReadAmbientPed()
        {
            return new AmbientPedData
            {
                Id        = ReadUInt(),
                ModelHash = ReadUInt(),
                X = ReadFloat(), Y = ReadFloat(), Z = ReadFloat(),
                Heading   = ReadFloat(),
                Health    = ReadInt(),
                Dead      = ReadBool(),
            };
        }
    }
}
