using System.Runtime.InteropServices;
namespace NRemote.Core;

[StructLayout(LayoutKind.Sequential)]
public struct AudioMediaStats
{
    public uint State, Muted;
    public int Error;
    public uint Reserved;
    public ulong Packets, Concealed, Dropped;
    public readonly bool Available => State is 1 or 2;
    public readonly string Status => State switch
    {
        0 => "",
        1 => " · 音频等待数据",
        2 => Muted != 0 ? " · 音频静音" : " · Opus 双声道",
        _ => " · 音频不可用"
    };
}
