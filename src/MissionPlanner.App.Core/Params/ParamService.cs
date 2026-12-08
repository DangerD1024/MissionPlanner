using System.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using log4net;
using MissionPlanner.App.Core.Session;
using MissionPlanner.Utilities;

namespace MissionPlanner.App.Core.Params;

/// <summary>A parameter value with its documentation, as screens show it.</summary>
public sealed record ParamEntry(string Name, double Value, double? Default, ParamMeta? Meta);

/// <summary>Result of writing several parameters.</summary>
public sealed record ParamWriteResult(int Written, IReadOnlyList<string> Failed, bool RebootRequired);

/// <summary>
/// The connected vehicle's parameters and their documentation. Values live in the library's
/// <c>MAVState.param</c>; writes are serialised because the library holds the port during each.
/// Events are raised on the UI thread.
/// </summary>
public sealed partial class ParamService : ObservableObject
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ParamService));

    private readonly Services.AppServices _services;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private IReadOnlyDictionary<string, ParamMeta> _meta = new Dictionary<string, ParamMeta>();

    public ParamService(Services.AppServices services)
    {
        _services = services;
        services.Session.Mav.ParamListChanged += (_, _) => services.Dispatcher.Post(OnParamsReplaced);
        services.Session.StateChanged += (_, state) =>
        {
            if (state == LinkState.Connected)
                services.Dispatcher.Post(() => _ = LoadMetadataAsync());
            else if (state == LinkState.Disconnected)
            {
                // a download still running for the closed link stops at once
                Volatile.Read(ref _downloadCancel)?.Cancel();
                services.Dispatcher.Post(OnParamsReplaced);
            }
        };
    }

    private VehicleSession Session => _services.Session;

    /// <summary>Raised on the UI thread when the whole list is (re)loaded or the vehicle changes.</summary>
    public event EventHandler? ParamsChanged;

    /// <summary>Raised on the UI thread when documentation for the current vehicle has loaded.</summary>
    public event EventHandler? MetadataChanged;

    [ObservableProperty]
    private bool _metadataLoaded;

    /// <summary>
    /// The parameter list is being downloaded (after a connect, F5, a refresh). The link and the screens stay
    /// usable meanwhile; the pages that need parameters appear and fill in when it ends (<see cref="ParamsChanged"/>).
    /// </summary>
    [ObservableProperty]
    private bool _isDownloading;

    /// <summary>Percent of the running download, -1 while unknown (asking for MAVFTP, waiting for the first value).</summary>
    [ObservableProperty]
    private int _downloadPercent = -1;

    /// <summary>The library's line for the running download ("Getting Param MAVFTP 1-1 : ...").</summary>
    [ObservableProperty]
    private string _downloadStatus = "";

    private CancellationTokenSource? _downloadCancel;
    private int _downloadId;
    private int _downloadEnded;

    /// <summary>
    /// How many parameters the vehicle has given. Asked several times a second (which pages are available):
    /// only the count, never a sorted copy of the list.
    /// </summary>
    public int Count
    {
        get
        {
            try
            {
                return Session.Vehicle.param.Count;
            }
            catch (InvalidOperationException)
            {
                return 0; // the list is being replaced
            }
        }
    }

    public bool HasParams => Count > 0;

    public bool Has(string name) => Session.Vehicle.param.ContainsKey(name);

    public double? Get(string name)
    {
        var p = Session.Vehicle.param[name];
        return p == null ? null : Clean(p);
    }

    /// <summary>
    /// The value as the autopilot holds it. The library decodes REAL32 through double, so an
    /// integer parameter of 57 can read back as 56.99999999999999 and fail equality with its
    /// documented values; integers are rounded and floats reduced to float precision.
    /// </summary>
    public static double Clean(MAVLink.MAVLinkParam p)
    {
        var v = p.Value;
        if (double.IsNaN(v) || double.IsInfinity(v))
            return v;
        return p.TypeAP switch
        {
            MAVLink.MAV_PARAM_TYPE.REAL32 or MAVLink.MAV_PARAM_TYPE.REAL64 => (double)(decimal)(float)v,
            _ => Math.Round(v),
        };
    }

    /// <summary>The first of several aliases (renamed parameters) that exists on this vehicle.</summary>
    public string? FirstExisting(params string[] names) => names.FirstOrDefault(Has);

    public ParamMeta? Meta(string name)
    {
        if (_meta.TryGetValue(name, out var m))
            return m;

        // instance-numbered names share docs with their first instance in some files
        return null;
    }

    /// <summary>A copy of the current list, safe to enumerate while the link updates it.</summary>
    public IReadOnlyList<ParamEntry> Snapshot()
    {
        List<MAVLink.MAVLinkParam> list;
        try
        {
            list = Session.Vehicle.param.ToList();
        }
        catch (InvalidOperationException)
        {
            // modified while copying; one retry is enough in practice
            list = Session.Vehicle.param.ToList();
        }

        return list
            .Where(p => p != null)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new ParamEntry(p.Name, Clean(p), p.default_value, Meta(p.Name)))
            .ToList();
    }

    /// <summary>Writes one parameter. Returns false if the vehicle rejected it or does not have it.</summary>
    public async Task<bool> SetAsync(string name, double value)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var v = Session.Vehicle;
            return await Task.Run(() => Session.Mav.setParam(v.sysid, v.compid, name, value)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("set " + name, ex);
            return false;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Writes several parameters, *_ENABLE ones first (they create others), and reports which failed
    /// and whether any needs a reboot.
    /// </summary>
    public async Task<ParamWriteResult> SetManyAsync(IReadOnlyDictionary<string, double> values, IProgress<OperationProgress>? progress = null)
    {
        var ordered = values.Keys.OrderByDescending(k => k.EndsWith("ENABLE", StringComparison.Ordinal)).ThenBy(k => k, StringComparer.Ordinal).ToList();
        var failed = new List<string>();
        var reboot = false;
        for (var i = 0; i < ordered.Count; i++)
        {
            var name = ordered[i];
            progress?.Report(new OperationProgress(i * 100 / Math.Max(1, ordered.Count), "Writing " + name));
            if (await SetAsync(name, values[name]).ConfigureAwait(false))
                reboot |= Meta(name)?.RebootRequired == true;
            else
                failed.Add(name);
        }

        progress?.Report(new OperationProgress(100, "Done"));

        // enabling a feature adds parameters: fetch the list again when the count no longer matches
        var list = Session.Vehicle.param;
        if (list.TotalReceived != list.TotalReported && !Session.Cs.armed)
            await RefreshAsync(progress).ConfigureAwait(false);

        return new ParamWriteResult(ordered.Count - failed.Count, failed, reboot);
    }

    /// <summary>
    /// Downloads the full list again (MAVFTP when available) off the UI thread. <see cref="IsDownloading"/>,
    /// <see cref="DownloadPercent"/> and <see cref="DownloadStatus"/> follow it; a disconnect or a newer
    /// refresh stops it (the list then stays as it was).
    /// </summary>
    public async Task RefreshAsync(IProgress<OperationProgress>? progress = null)
    {
        var id = Interlocked.Increment(ref _downloadId);
        var cancel = new CancellationTokenSource();
        Interlocked.Exchange(ref _downloadCancel, cancel)?.Cancel();
        var shown = new DownloadProgress(this, id, progress);
        shown.Report(new OperationProgress(-1, "Getting parameters…"));
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var v = Session.Vehicle;
            if (!cancel.IsCancellationRequested)
            {
                // the library reports its MAVFTP / PARAM_VALUE progress and looks for a cancel through this reporter
                var reporter = new Links.BackgroundProgressReporter(shown, cancel.Token);
                await Task.Run(() =>
                {
                    Session.Mav.frmProgressReporter = reporter;
                    Session.Mav.getParamListMavftp(v.sysid, v.compid);
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeGate.Release();
            Volatile.Write(ref _downloadEnded, id);
            Interlocked.CompareExchange(ref _downloadCancel, null, cancel);
            _services.Dispatcher.Post(() =>
            {
                if (id != Volatile.Read(ref _downloadId))
                    return; // a newer download runs and shows itself
                IsDownloading = false;
                DownloadPercent = -1;
                DownloadStatus = "";
            });
        }

        _services.Dispatcher.Post(OnParamsReplaced);
    }

    /// <summary>Passes a download's progress on, and shows it in <see cref="IsDownloading"/> and the rest while it is the current one.</summary>
    private sealed class DownloadProgress(ParamService owner, int id, IProgress<OperationProgress>? inner) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            inner?.Report(value);
            owner._services.Dispatcher.Post(() =>
            {
                if (id != Volatile.Read(ref owner._downloadId) || id == Volatile.Read(ref owner._downloadEnded))
                    return; // replaced, or a late report after the end
                owner.IsDownloading = true;
                owner.DownloadPercent = value.Percent;
                if (!string.IsNullOrEmpty(value.Status))
                    owner.DownloadStatus = value.Status;
            });
        }
    }

    /// <summary>Saves the current values to the vehicle's flash (normally automatic).</summary>
    public Task<bool> CommitToFlashAsync()
    {
        var v = Session.Vehicle;
        return Task.Run(() => Session.Mav.doCommand(v.sysid, v.compid, MAVLink.MAV_CMD.PREFLIGHT_STORAGE, 1, 0, 0, 0, 0, 0, 0));
    }

    public static Dictionary<string, double> LoadFile(string path) => ParamFile.loadParamFile(path);

    public void SaveFile(string path, IEnumerable<ParamEntry>? entries = null)
    {
        var table = new Hashtable();
        foreach (var e in entries ?? Snapshot())
            table[e.Name] = e.Value;
        ParamFile.SaveParamFile(path, table);
    }

    public async Task LoadMetadataAsync()
    {
        var cs = Session.Cs;
        try
        {
            _meta = await ParamMetadata.LoadAsync(cs.firmware, cs.version).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn("metadata", ex);
        }

        _services.Dispatcher.Post(() =>
        {
            MetadataLoaded = _meta.Count > 0;
            MetadataChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnParamsReplaced()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasParams));
        ParamsChanged?.Invoke(this, EventArgs.Empty);
    }
}
