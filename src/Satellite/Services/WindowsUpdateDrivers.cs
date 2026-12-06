using System.Runtime.InteropServices;
using Satellite.Infrastructure;
using Satellite.Models;

namespace Satellite.Services;

public sealed record InstallResult(bool Success, bool RebootRequired, Tx Message);

/// <summary>
/// Uses the built-in Windows Update Agent (COM) to find and install newer drivers.
/// Free, official and Microsoft-signed: this is Satellite's driver source.
/// </summary>
public static class WindowsUpdateDrivers
{
    private const string ClientId = "Satellite Driver Updater";

    private static dynamic NewSession()
    {
        var t = Type.GetTypeFromProgID("Microsoft.Update.Session")
                ?? throw new InvalidOperationException("Windows Update Agent is not available on this PC.");
        dynamic session = Activator.CreateInstance(t)!;
        session.ClientApplicationID = ClientId;
        return session;
    }

    /// <summary>Asks Windows Update for every driver it offers that isn't installed yet.</summary>
    public static List<DriverUpdate> Search()
    {
        dynamic session = NewSession();
        dynamic searcher = session.CreateUpdateSearcher();
        searcher.Online = true;

        dynamic result;
        try
        {
            result = searcher.Search("IsInstalled=0 and Type='Driver'");
        }
        catch (COMException ex)
        {
            throw new TxException(Describe(ex.HResult), ex);
        }

        var list = new List<DriverUpdate>();
        dynamic updates = result.Updates;
        int count = updates.Count;
        for (int i = 0; i < count; i++)
        {
            dynamic u = updates[i];
            string? hwid = u.DriverHardwareID;
            if (string.IsNullOrWhiteSpace(hwid)) continue;

            DateTime? date = null;
            try { date = ((DateTime)u.DriverVerDate).Date; } catch { }

            decimal size = 0;
            try { size = (decimal)u.MaxDownloadSize; } catch { }

            list.Add(new DriverUpdate
            {
                Title = (string)u.Title,
                HardwareId = hwid,
                Date = date,
                Provider = u.DriverProvider,
                Model = u.DriverModel,
                SizeBytes = size,
                ComUpdate = u,
            });
        }
        return list;
    }

    /// <summary>Pairs each offered driver with the device whose hardware/compatible IDs match it.</summary>
    public static void Match(IEnumerable<DriverDevice> devices, IReadOnlyList<DriverUpdate> updates)
    {
        foreach (var d in devices)
        {
            var ids = new HashSet<string>(d.HardwareIds.Concat(d.CompatibleIds), StringComparer.OrdinalIgnoreCase);
            if (ids.Count == 0) continue;

            var best = updates
                .Where(u => ids.Contains(u.HardwareId))
                .OrderByDescending(u => u.Date ?? DateTime.MinValue)
                .FirstOrDefault();
            if (best is null) continue;

            // Only count it when it is actually newer than what's installed (or nothing is installed).
            var newer = d.DriverDate is null || best.Date is null || best.Date > d.DriverDate;
            if (!newer) continue;

            d.Update = best;
            if (d.State != DeviceState.Missing) d.State = DeviceState.Outdated;
        }
    }

    /// <summary>Downloads and installs one driver. Requires administrator rights.</summary>
    public static InstallResult Install(DriverUpdate update)
    {
        if (update.ComUpdate is null) return new(false, false, Tx.Of("Nothing to install."));

        try
        {
            dynamic session = NewSession();
            dynamic u = update.ComUpdate;

            var collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!;
            dynamic coll = Activator.CreateInstance(collType)!;
            if (!(bool)u.EulaAccepted) u.AcceptEula();
            coll.Add(u);

            dynamic downloader = session.CreateUpdateDownloader();
            downloader.Updates = coll;
            dynamic dl = downloader.Download();
            int dlCode = dl.ResultCode;
            if (dlCode is not (2 or 3)) return new(false, false, Tx.Of("Download failed (code {0}).", dlCode));

            dynamic installer = session.CreateUpdateInstaller();
            installer.Updates = coll;
            dynamic ir = installer.Install();
            int code = ir.ResultCode;
            bool reboot = ir.RebootRequired;

            return code is 2 or 3
                ? new(true, reboot, reboot ? Tx.Of("Updated — restart needed") : Tx.Of("Updated ✓"))
                : new(false, reboot, Tx.Of("Install failed (code {0}).", code));
        }
        catch (COMException ex)
        {
            ErrorLog.Write("Windows Update install: " + update.Title, ex);
            return new(false, false, Describe(ex.HResult));
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Windows Update install: " + update.Title, ex);
            return new(false, false, Tx.Raw(ex.Message));
        }
    }

    private static Tx Describe(int hr) => (uint)hr switch
    {
        0x8024402C or 0x80072EE7 or 0x80072EFD or 0x8024401C =>
            Tx.Of("Couldn't reach Windows Update. Check your internet connection."),
        0x80240024 => Tx.Of("Windows Update found no drivers to offer."),
        0x8024001E => Tx.Of("The operation was cancelled."),
        0x80070005 => Tx.Of("Access denied. Run Satellite as administrator."),
        0x8024002E => Tx.Of("Windows Update is disabled by policy on this PC."),
        _ => Tx.Of("Windows Update error 0x{0:X8}.", hr),
    };
}
