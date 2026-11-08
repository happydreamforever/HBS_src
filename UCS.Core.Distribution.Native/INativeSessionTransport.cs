using System;

namespace UCS.Core.Distribution.Native;

// Native game encryption belongs to the player session. The gateway owns the
// socket/TLS connection and forwards these exact original seven-byte frames.
internal interface INativeSessionTransport
{
    bool IsConnected { get; }
    void Send(byte[] frame);
    void Close();
}
