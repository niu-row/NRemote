using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NRemote.Core;
using NRemote.Protocol;

namespace NRemote.Windows;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeInputEvent
{
    public uint Kind;
    public int X, Y;
    public uint Code, Down, Extended;
    public int Wheel;
}

internal sealed class InputLeaseHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public InputLeaseHandle() : base(true) { }
    protected override bool ReleaseHandle() { InputLease.Close(handle); return true; }
}

internal sealed class InputLease : IDisposable
{
    private readonly InputLeaseHandle _handle;
    private readonly byte[] _cursorPixels=new byte[DesktopProtocol.MaxCursorDimension*DesktopProtocol.MaxCursorDimension*4];
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCursorState
    {
        public ulong Shape;
        public uint Visible,OnDisplay;
        public int X,Y;
        public uint Width,Height,HotspotX,HotspotY,Written;
    }
    [DllImport("NRemote.Native.dll", ExactSpelling=true)]
    private static extern int nr_input_cursor(InputLeaseHandle lease,ulong knownShape,out NativeCursorState state,
        [Out] byte[] rgba,uint capacity);
    [DllImport("NRemote.Native.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int nr_input_open(string display, int x, int y, uint width, uint height, out InputLeaseHandle lease);
    [DllImport("NRemote.Native.dll", ExactSpelling = true)]
    private static extern unsafe int nr_input_send(InputLeaseHandle lease, NativeInputEvent* input, uint count);
    [DllImport("NRemote.Native.dll", ExactSpelling = true, EntryPoint = "nr_input_close")]
    internal static extern void Close(nint lease);

    public InputLease(Display display)
    {
        Marshal.ThrowExceptionForHR(nr_input_open(display.Id, display.X, display.Y,
            display.Current.Width, display.Current.Height, out _handle));
    }

    public unsafe void Send(InputBatch batch)
    {
        DesktopProtocol.Validate(batch);
        int count=batch.Events.Count;
        NativeInputEvent* events=stackalloc NativeInputEvent[count];
        for(int i=0;i<count;++i)
        {
            var x=batch.Events[i];
            events[i]=new NativeInputEvent
            {
                Kind=(uint)x.Kind,X=x.X,Y=x.Y,Code=x.Code,Down=x.Down?1u:0u,
                Extended=x.Extended?1u:0u,Wheel=x.Wheel
            };
        }
        Marshal.ThrowExceptionForHR(nr_input_send(_handle,events,(uint)count));
    }

    public CursorState ReadCursor(uint generation,ulong knownShape)
    {
        Marshal.ThrowExceptionForHR(nr_input_cursor(_handle,knownShape,out var s,_cursorPixels,(uint)_cursorPixels.Length));
        if(s.Written>_cursorPixels.Length)throw new InvalidDataException("Invalid native cursor.");
        return new CursorState{Generation=generation,Visible=s.Visible!=0,OnDisplay=s.OnDisplay!=0,
            X=s.X,Y=s.Y,Shape=s.Shape,Width=s.Width,Height=s.Height,HotspotX=s.HotspotX,HotspotY=s.HotspotY,
            Rgba=s.Written==0?Google.Protobuf.ByteString.Empty:Google.Protobuf.ByteString.CopyFrom(_cursorPixels,0,(int)s.Written)};
    }

    public void Dispose() => _handle.Dispose();
}
