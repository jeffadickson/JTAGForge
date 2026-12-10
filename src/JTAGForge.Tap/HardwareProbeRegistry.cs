using System.Globalization;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Devices;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Transports.FtdiLegacy;
using FpgaLoader.Transports.Network;
using FpgaLoader.Transports.Usb;
using LogForge.StaticLogger;
using RailwayForge;

namespace JTAGForge.Tap;

/// <summary>A recognized USB JTAG probe detected on the host.</summary>
/// <param name="Endpoint">Canonical JTAGForge probe URI (e.g. <c>ftdi://ft2232/A</c>).</param>
/// <param name="CableId">Matched <c>FpgaLoader.Catalog</c> cable identifier.</param>
/// <param name="DriverKind">Underlying driver kind (<c>ftdi-mpsse</c>, <c>ch347</c>, <c>dirty-jtag</c>).</param>
/// <param name="Manufacturer">USB manufacturer string.</param>
/// <param name="Product">USB product string.</param>
/// <param name="Serial">USB serial number, if present.</param>
/// <param name="Vid">USB Vendor ID.</param>
/// <param name="Pid">USB Product ID.</param>
public sealed record class DetectedProbe(
    string Endpoint,
    string CableId,
    string DriverKind,
    string Manufacturer,
    string Product,
    string Serial,
    ushort Vid,
    ushort Pid);

/// <summary>
/// Opens startup-pinned hardware and network JTAG transports via <c>FPGALoader</c>
/// (<c>ftdi://</c>, <c>ftdi-legacy://</c>, <c>ch347://</c>, <c>dirtyjtag://</c>, <c>xvc://</c>, <c>rbb://</c>,
/// <c>usb://auto</c>, and <c>simulated://</c>).
/// <satisfies id="JF-TAP-002"/>
/// <satisfies id="JF-MCP-001"/>
/// </summary>
public static class HardwareProbeRegistry
{
    private static readonly string[] AllowedSchemes =
    [
        "simulated://",
        "ftdi://",
        "ftdi-legacy://",
        "ch347://",
        "dirtyjtag://",
        "xvc://",
        "rbb://",
        "usb://",
    ];

    /// <summary>Validates that <paramref name="probeEndpoint"/> uses a supported JTAGForge probe URI scheme.</summary>
    public static Result<Unit, JtagError> ValidateEndpoint(string probeEndpoint)
    {
        if (string.IsNullOrWhiteSpace(probeEndpoint))
            return new JtagError.Validation("probe", "Probe endpoint URI is required.");

        string trimmed = probeEndpoint.Trim();
        if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return Unit.Value;

        if (!AllowedSchemes.Any(s => trimmed.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
        {
            return new JtagError.Validation(
                "probe",
                $"Unsupported probe endpoint '{probeEndpoint}'. Supported schemes: simulated://, ftdi://, ftdi-legacy://, ch347://, dirtyjtag://, xvc://, rbb://, usb://auto.");
        }

        return Unit.Value;
    }

    /// <summary>Scans local USB buses for recognized JTAG probes using <c>FpgaLoader.Catalog</c>.</summary>
    public static Result<IReadOnlyList<DetectedProbe>, JtagError> ScanUsbProbes()
    {
        using var stage = Log.Stage("probe.usb.scan");
        try
        {
            HardwareCatalog catalog = HardwareCatalog.Default;
            var scan = UsbDeviceEnumerator.ScanUsb(catalog);
            if (scan.IsFailure)
                return new JtagError.TransportFault("usb", scan.Error!.Message);

            var probes = new List<DetectedProbe>();
            foreach (UsbDeviceInfo dev in scan.Value!)
            {
                string cableId = string.IsNullOrWhiteSpace(dev.MatchedCableId) ? "ft2232" : dev.MatchedCableId;
                CableDescriptor? cable = catalog.FindCable(cableId);
                string driver = cable?.DriverKind ?? "ftdi-mpsse";
                string scheme = driver switch
                {
                    "ch347" => "ch347",
                    "dirty-jtag" => "dirtyjtag",
                    _ => "ftdi",
                };
                string serialQuery = string.IsNullOrWhiteSpace(dev.SerialNumber)
                    ? ""
                    : $"?serial={Uri.EscapeDataString(dev.SerialNumber)}";
                string endpoint = scheme == "ftdi"
                    ? $"ftdi://{cableId}/A{serialQuery}"
                    : $"{scheme}://{cableId}{serialQuery}";

                probes.Add(new DetectedProbe(
                    endpoint,
                    cableId,
                    driver,
                    dev.Manufacturer ?? "",
                    dev.Product ?? "",
                    dev.SerialNumber ?? "",
                    dev.VendorId,
                    dev.ProductId));
            }

            return probes;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new JtagError.TransportFault("usb", $"Native libusb library could not be loaded: {ex.Message}");
        }
    }

    /// <summary>Opens the JTAG transport pinned by <paramref name="probeEndpoint"/> at <paramref name="clockHz"/>.</summary>
    public static async ValueTask<Result<IBatchedJtagTransport, JtagError>> OpenAsync(
        string probeEndpoint,
        uint clockHz = 6_000_000,
        CancellationToken cancellationToken = default)
    {
        if (ValidateEndpoint(probeEndpoint).TryGetError(out JtagError? valErr))
            return valErr;

        using var stage = Log.Stage("probe.open");
        string trimmed = probeEndpoint.Trim();

        if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("usb://auto", StringComparison.OrdinalIgnoreCase))
        {
            if (!ScanUsbProbes().TryGetValue(out IReadOnlyList<DetectedProbe>? detected, out JtagError? scanErr))
                return scanErr;
            if (detected.Count == 0)
            {
                return new JtagError.TransportFault(
                    "usb",
                    "No recognized USB JTAG probe detected. Connect a Tang Primer 20K Dock / FTDI / CH347 probe or use simulated://tang-primer-20k-dock.");
            }

            return await OpenAsync(detected[0].Endpoint, clockHz, cancellationToken).ConfigureAwait(false);
        }

        if (trimmed.StartsWith("simulated://", StringComparison.OrdinalIgnoreCase))
        {
            string target = trimmed["simulated://".Length..].Trim().ToLowerInvariant();
            return target switch
            {
                "tang-primer-20k" => BoundaryScanSimulatedTransport.CreateTangPrimer20kBench(),
                "tang-primer-20k-dock" => BoundaryScanSimulatedTransport.CreateTangPrimer20kDockBench(),
                _ => new JtagError.Validation("probe", $"Unknown simulated probe '{probeEndpoint}'."),
            };
        }

        if (trimmed.StartsWith("xvc://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHostPort(trimmed["xvc://".Length..], 2542, out string host, out int port, out JtagError? hpErr))
                return hpErr!;
            var conn = await XvcClientTransport.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            if (conn.IsFailure)
                return new JtagError.TransportFault("xvc", conn.Error!.Message);
            XvcClientTransport xvc = conn.Value!;
            var clk = await xvc.SetClockHzAsync(clockHz, cancellationToken).ConfigureAwait(false);
            if (clk.IsFailure)
            {
                await xvc.DisposeAsync().ConfigureAwait(false);
                return new JtagError.TransportFault("xvc", clk.Error!.Message);
            }

            return xvc;
        }

        if (trimmed.StartsWith("rbb://", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHostPort(trimmed["rbb://".Length..], 3335, out string host, out int port, out JtagError? hpErr))
                return hpErr!;
            var conn = await RemoteBitbangTransport.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return conn.IsFailure
                ? new JtagError.TransportFault("rbb", conn.Error!.Message)
                : conn.Value!;
        }

        try
        {
            return await OpenUsbProbeAsync(trimmed, clockHz, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new JtagError.TransportFault("usb", $"Native USB/FTDI library could not be loaded: {ex.Message}");
        }
    }

    private static async ValueTask<Result<IBatchedJtagTransport, JtagError>> OpenUsbProbeAsync(
        string endpoint, uint clockHz, CancellationToken ct)
    {
        int sep = endpoint.IndexOf("://", StringComparison.Ordinal);
        string scheme = endpoint[..sep].ToLowerInvariant();
        string rest = endpoint[(sep + 3)..];

        string pathPart = rest;
        Dictionary<string, string> query = new(StringComparer.OrdinalIgnoreCase);
        int qIdx = rest.IndexOf('?');
        if (qIdx >= 0)
        {
            pathPart = rest[..qIdx];
            foreach (string pair in rest[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                    query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        string[] segs = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string cableId = segs.Length > 0 && !segs[0].Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? segs[0]
            : scheme switch { "ch347" => "ch347", "dirtyjtag" => "dirtyjtag", _ => "ft2232" };
        string? channelStr = segs.Length > 1 ? segs[1] : null;
        string? serial = query.GetValueOrDefault("serial");

        CableDescriptor? cable = HardwareCatalog.Default.FindCable(cableId);
        ushort defaultVid = scheme == "ch347" ? (ushort)0x1A86 : (ushort)0x0403;
        ushort defaultPid = scheme == "ch347" ? (ushort)0x55DD : (ushort)0x6010;

        ushort vid = TryParseUShort(query.GetValueOrDefault("vid")) ?? cable?.VendorId ?? defaultVid;
        ushort pid = TryParseUShort(query.GetValueOrDefault("pid")) ?? cable?.ProductId ?? defaultPid;
        int ftdiChannel = ParseFtdiInterface(channelStr ?? cable?.DefaultInterface);

        if (scheme == "ftdi-legacy")
        {
            var opened = LibFtdiMpsseTransport.Open(string.Empty, vid, pid, ftdiChannel, serial, clockHz);
            return opened.IsFailure
                ? new JtagError.TransportFault("ftdi-legacy", opened.Error!.Message)
                : opened.Value!;
        }

        int usbInterface = scheme == "ch347" ? 2 : ftdiChannel - 1;
        var usbRes = UsbDeviceEnumerator.OpenUsbDevice(vid, pid, usbInterface, serial, null, null);
        if (usbRes.IsFailure)
            return new JtagError.TransportFault(scheme, usbRes.Error!.Message);

        IUsbEndpointIo usb = usbRes.Value!;
        if (scheme == "ftdi")
        {
            var mpsse = new FtdiMpsseUsbTransport(usb, cableId, ftdiChannel);
            var init = await mpsse.InitializeAsync(
                    clockHz, ct,
                    cable?.MpsseLowVal ?? 0x08,
                    cable?.MpsseLowDir ?? 0x0B,
                    cable?.MpsseHighVal,
                    cable?.MpsseHighDir)
                .ConfigureAwait(false);
            if (init.IsFailure)
            {
                await mpsse.DisposeAsync().ConfigureAwait(false);
                return new JtagError.TransportFault("ftdi", init.Error!.Message);
            }

            return mpsse;
        }

        IBatchedJtagTransport transport = scheme == "ch347"
            ? new Ch347JtagTransport(usb)
            : new DirtyJtagTransport(usb);
        var setClk = await transport.SetClockHzAsync(clockHz, ct).ConfigureAwait(false);
        if (setClk.IsFailure)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            return new JtagError.TransportFault(scheme, setClk.Error!.Message);
        }

        return transport;
    }

    private static bool TryParseHostPort(string raw, int defaultPort, out string host, out int port, out JtagError? error)
    {
        host = "";
        port = defaultPort;
        error = null;
        string s = raw.Trim().TrimEnd('/');
        if (s.Length == 0)
        {
            error = new JtagError.Validation("probe", "Network probe endpoint requires a host.");
            return false;
        }

        int colon = s.LastIndexOf(':');
        if (colon > 0)
        {
            host = s[..colon];
            if (!int.TryParse(s[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is <= 0 or > 65535)
            {
                error = new JtagError.Validation("probe", $"Invalid port in endpoint '{raw}'.");
                return false;
            }
        }
        else
        {
            host = s;
        }

        return true;
    }

    private static int ParseFtdiInterface(string? value) =>
        (value ?? "A").Trim().ToUpperInvariant() switch
        {
            "B" or "1" or "INTERFACE_B" => 2,
            "C" or "2" or "INTERFACE_C" => 3,
            "D" or "3" or "INTERFACE_D" => 4,
            _ => 1,
        };

    private static ushort? TryParseUShort(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hexVal))
            return hexVal;
        return ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort decVal) ? decVal : null;
    }
}
