using MessagePack;
using StarTruckMP.Shared.Cmd;

namespace StarTruckMP.Shared.Dto
{
    /// <summary>
    /// 20 ms of speech from another player. Clients before protocol 8 only know the first two values and
    /// play everything as radio, so they are only sent that.
    /// </summary>
    [MessagePackObject]
    public class VoiceDto
    {
        [Key(0)]
        public int NetId { get; set; }

        [Key(1)]
        public byte[] OpusData { get; set; } = [];

        [Key(2)]
        public VoiceChannel Channel { get; set; }

        [Key(3)]
        public ushort Sequence { get; set; }

        [Key(4)]
        public bool Last { get; set; }
    }
}