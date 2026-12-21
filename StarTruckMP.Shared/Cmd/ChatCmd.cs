using MessagePack;

namespace StarTruckMP.Shared.Cmd
{
    [MessagePackObject]
    public class ChatCmd
    {
        [Key(0)]
        public string Text { get; set; } = string.Empty;
    }
}
