using System.Net.Sockets;
using AppRoute.Contracts;

namespace AppRoute.Proxy;

public sealed class RedirectReadException(string message, Exception? inner = null) : IOException(message, inner);

public sealed record WfpRedirectMetadata(RedirectContext Context, byte[] Records);

public static class WfpRedirectReader
{
    // _WSAIOW(IOC_VENDOR, 220..222), as defined in the Windows SDK mstcpip.h.
    private const int QueryRecords = unchecked((int)0x980000DC);
    private const int QueryContext = unchecked((int)0x980000DD);
    private const int SetRecords = unchecked((int)0x980000DE);
    public const int MaxRecordBytes = 16 * 1024;

    public static WfpRedirectMetadata Read(Socket accepted)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        try
        {
            var rawContext = new byte[RedirectContextCodec.Size];
            var contextLength = accepted.IOControl(QueryContext, null, rawContext);
            var error = "InvalidSize";
            RedirectContext? context = null;
            if (contextLength != rawContext.Length ||
                !RedirectContextCodec.TryRead(rawContext, out context, out error) || context is null)
                throw new RedirectReadException($"Invalid WFP redirect context: {error}.");
            var rawRecords = new byte[MaxRecordBytes];
            var recordsLength = accepted.IOControl(QueryRecords, null, rawRecords);
            if (recordsLength is <= 0 or > MaxRecordBytes)
                throw new RedirectReadException("Invalid WFP redirect records size.");
            return new WfpRedirectMetadata(context, rawRecords[..recordsLength]);
        }
        catch (SocketException ex)
        {
            throw new RedirectReadException("The accepted socket has no valid WFP redirect metadata.", ex);
        }
    }

    public static void ApplyRecords(Socket outbound, byte[] records)
    {
        ArgumentNullException.ThrowIfNull(outbound);
        if (records is null || records.Length is <= 0 or > MaxRecordBytes)
            throw new RedirectReadException("Invalid WFP redirect records size.");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        try { _ = outbound.IOControl(SetRecords, records, Array.Empty<byte>()); }
        catch (SocketException ex)
        {
            throw new RedirectReadException("Cannot attach WFP redirect records to the proxy socket.", ex);
        }
    }
}
