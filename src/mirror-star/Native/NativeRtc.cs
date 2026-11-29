using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace AaaP2p;

internal static partial class NativeRtc
{
    private const string Library = "datachannel";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Configuration
    {
        internal nint Servers;
        internal int ServerCount;
        internal nint Proxy;
        internal nint BindAddress;
        internal int Certificate;
        internal int TransportPolicy;
        internal byte EnableIceTcp;
        internal byte EnableIceUdpMux;
        internal byte DisableAutoNegotiation;
        internal byte ForceMediaTransport;
        internal ushort PortBegin;
        internal ushort PortEnd;
        internal int Mtu;
        internal int MaximumMessageSize;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StateCallback(int id, int state, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void TransitionCallback(int id, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MessageCallback(int id, nint message, int size, nint context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreatePeerConnection(in Configuration config);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeletePeerConnection(int peer);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeleteDataChannel(int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetStateChangeCallback(int peer, StateCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetGatheringStateChangeCallback(int peer, StateCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetDataChannelCallback(int peer, StateCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetOpenCallback(int channel, TransitionCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetClosedCallback(int channel, TransitionCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetMessageCallback(int channel, MessageCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreateDataChannel(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetDataChannelLabel(int channel, [Out] byte[] label, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetLocalDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetLocalDescription(int peer, [Out] byte[] sdp, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetRemoteDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetSelectedCandidatePair(int peer, [Out] byte[] local, int localLength,
        [Out] byte[] remote, int remoteLength);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool rtcIsOpen(int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetBufferedAmount(int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSendMessage(int channel, byte[] message, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcClose(int channel);
}
