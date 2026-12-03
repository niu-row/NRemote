using System.Diagnostics;
using System.Text.Json;

namespace NRemote.Windows;

/// <summary>Owns the original display state across every mode transition in one session.</summary>
public sealed class DisplayGuardEngine
{
    // Last is the last fully committed state. Pending and ObservedMode describe
    // the write-ahead transaction, including a crash between mode and DPI writes.
    private sealed record Workspace(DisplayState[] Original, DisplayState[] Leased, WorkspaceWindows.Snapshot[] Windows);
    private sealed record Journal(int Version, DisplayState Original, DisplayState Last,
        DisplayState? Pending = null, DisplayState? ObservedMode = null, uint DpiTarget = 0, Workspace? Primary = null);

    private readonly string _path;
    private readonly IDisplayLeaseBackend _backend;
    private Journal? _journal;
    private bool _dynamic;
    private readonly HashSet<(long Window,uint Pid,long Started,string Class)> _seenWindows=[];
    private static (long,uint,long,string) WindowKey(WorkspaceWindows.Snapshot w)=>(w.Window,w.Pid,w.Started,w.Class);

    public DisplayGuardEngine() : this(DisplayGuardProtocol.JournalPath, new NativeDisplayLeaseBackend()) { }
    internal DisplayGuardEngine(string path, IDisplayLeaseBackend backend) => (_path, _backend) = (path, backend);

    private static bool Same(DisplayState a, DisplayState b) =>
        a.SameLayout(b) && (a.Active == 0 || a.DpiPercent == b.DpiPercent);

    private void Save(Journal record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".new";
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, record, DisplayGuardProtocol.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            _journal = record;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void Clear()
    {
        if (File.Exists(_path)) File.Delete(_path);
        _journal = null;
    }

    private DisplayState WaitFor(DisplayState target, Func<DisplayState, bool> predicate)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            var current = _backend.Find(target);
            if (current is { } state && predicate(state)) return state;
            Thread.Sleep(100);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(4));
        throw new InvalidOperationException("Windows did not apply the exact requested display state.");
    }

    private static bool SameGroup(DisplayState[] expected, DisplayState[] current) =>
        expected.Length==current.Length && expected.All(s=>current.Count(x=>Same(s,x))==1);

    private bool WorkspaceCurrent(Workspace workspace,bool leased) =>
        SameGroup(leased?workspace.Leased:workspace.Original,_backend.ActivePhysical());

    private static bool GroupLayout(DisplayState[] expected,DisplayState[] current) =>
        expected.Length==current.Length&&expected.All(s=>current.Count(x=>s.SameLayout(x))==1);

    private bool WorkspaceLayout(Workspace workspace,bool leased) =>
        GroupLayout(leased?workspace.Leased:workspace.Original,_backend.ActivePhysical());

    private void RestorePhysicalScale(Workspace workspace,bool leased)
    {
        var expected=leased?workspace.Leased:workspace.Original;
        if(!WorkspaceLayout(workspace,leased))throw new InvalidOperationException("Physical display topology differs from the workspace.");
        foreach(var display in expected)
        {
            var current=_backend.Find(display)??throw new InvalidOperationException("Physical display unavailable.");
            if(current.DpiPercent==display.DpiPercent)continue;
            if(!DisplayTopology.SupportsScale(current,display.DpiPercent))
                throw new InvalidOperationException("The original physical display scale cannot be restored.");
            _backend.SetDpi(current,display.DpiPercent);
            WaitFor(display,x=>Same(x,display));
        }
    }

    private void ConfigureWorkspace(Workspace workspace,DisplayState current,DisplayState target,bool apply,bool recovering=false)
    {
        bool enable=target.Active!=0;
        var before=enable?workspace.Original:workspace.Leased;
        var after=enable?workspace.Leased:workspace.Original;
        var actual=_backend.ActivePhysical();
        if(!SameGroup(before,actual))
        {
            if(!recovering||enable||!GroupLayout(before,actual))throw new InvalidOperationException("Physical display layout changed locally.");
            // An interrupted primary switch can change per-monitor DPI before
            // its commit. The exact positions still establish ownership.
            before=before.Select(x=>actual.Single(a=>a.SameTarget(x))).ToArray();
        }
        _backend.Workspace(current,target.Mode,before,after,enable,apply);
    }

    private Workspace PrepareWorkspace(DisplayState before)
    {
        var physical=_backend.ActivePhysical();
        if(before.Active!=0||before.ManagedVirtual==0||physical.Length is <1 or >16||
           physical.Any(x=>x.ManagedVirtual!=0||x.Active==0||x.MutableMode==0||!x.Mode.Valid)||
           physical.Count(x=>x.X==0&&x.Y==0)!=1)
            throw new InvalidOperationException("Primary super screen requires a stable independent physical desktop.");
        int right=checked(physical.Max(x=>x.X+(int)x.Mode.Width));
        int y=physical.First(x=>x.X+(int)x.Mode.Width==right).Y;
        var leased=physical.Select(x=>{x.X=checked(x.X-right);x.Y=checked(x.Y-y);return x;}).ToArray();
        return new(physical,leased,[]);
    }

    private void ValidateChange(DisplayState current, DisplayState target, uint dpi)
    {
        if (!current.SameTarget(target) || current.MutableMode == 0 ||
            target.Active != 0 && !target.Mode.Valid ||
            target.Active == 0 && (current.ManagedVirtual == 0 || current.Active == 0) ||
            dpi != 0 && !DisplayTopology.StandardScales.Contains(dpi))
            throw new InvalidOperationException("Invalid or unsupported display mode.");
        if (current.Active != 0 && dpi != 0 &&
            (!DisplayTopology.SupportsScale(current, dpi) ||
             _journal is { Original.Active: 1 } journal &&
             !DisplayTopology.SupportsScale(journal.Original, journal.Original.DpiPercent)))
            throw new InvalidOperationException("The requested DPI or original scale cannot be restored safely.");
        if (!current.SameLayout(target))
        {
            if(_journal?.Primary is { } workspace&&current.Active!=target.Active)
                ConfigureWorkspace(workspace,current,target,false);
            else _backend.Validate(current, target.Mode, target.X, target.Y, target.Active != 0);
        }
    }

    private DisplayState Transition(DisplayState current, DisplayState target, uint dpi,bool recovering=false)
    {
        var journal = _journal ?? throw new InvalidOperationException("Missing display lease.");
        // Preserve the original snapshot even after multiple successful updates.
        journal = journal with { Last = current, Pending = target, ObservedMode = null, DpiTarget = dpi };
        Save(journal);
        var actual = current;
        if (!current.SameLayout(target))
        {
            if(journal.Primary is { } workspace&&current.Active!=target.Active)
                ConfigureWorkspace(workspace,current,target,true,recovering);
            else _backend.Configure(current, target.Mode, target.X, target.Y, target.Active != 0);
            actual = WaitFor(target, x => x.SameLayout(target, 1000) &&
                (journal.Primary is null||WorkspaceLayout(journal.Primary,target.Active!=0)));
            if(journal.Primary is { } primary)RestorePhysicalScale(primary,target.Active!=0);
        }
        Save(journal = journal with { ObservedMode = actual });
        if (actual.Active != 0 && dpi != 0 && actual.DpiPercent != dpi)
        {
            if (!DisplayTopology.SupportsScale(actual, dpi))
                throw new InvalidOperationException("The activated mode does not support the requested DPI.");
            _backend.SetDpi(actual, dpi);
            actual = WaitFor(actual, x => x.SameLayout(actual) && x.DpiPercent == dpi);
        }
        Save(journal with { Last=actual,Pending=null,ObservedMode=null,DpiTarget=0 });
        return actual;
    }

    public DisplayState Apply(DisplayLeaseSpec spec)
    {
        if (File.Exists(_path)) throw new InvalidOperationException("Recover the previous display lease first.");
        var before = _backend.Find(spec.Before) ?? throw new InvalidOperationException("Display is no longer available.");
        if (!Same(before, spec.Before) || before.MutableMode == 0 || !spec.Mode.Valid ||
            before.Active == 0 && before.ManagedVirtual == 0)
            throw new InvalidOperationException("Display configuration changed or is not authorized.");
        var intended = before;
        intended.Active = 1; intended.Mode = spec.Mode; intended.X = spec.X; intended.Y = spec.Y; intended.Rotation = 1;
        if (before.Active != 0 && spec.DpiPercent != 0 && !DisplayTopology.SupportsScale(before, before.DpiPercent))
            throw new InvalidOperationException("The original DPI cannot be restored safely.");
        Workspace? workspace=null;
        if(spec.PrimaryWorkspace)
        {
            if(spec.X!=0||spec.Y!=0||spec.DpiPercent!=0&&!DisplayTopology.StandardScales.Contains(spec.DpiPercent))
                throw new InvalidOperationException("Invalid primary workspace request.");
            workspace=PrepareWorkspace(before);
            ConfigureWorkspace(workspace,before,intended,false);
        }
        else ValidateChange(before, intended, spec.DpiPercent);
        if (spec.DryRun) return intended;
        _dynamic = spec.Dynamic;
        if(workspace is not null)workspace=workspace with { Windows=_backend.CaptureWindows() };
        Save(new Journal(workspace is null?2:3, before, before,Primary:workspace));
        if (Same(before, intended) && (spec.DpiPercent == 0 || spec.DpiPercent == before.DpiPercent)) return before;
        var active=Transition(before, intended, spec.DpiPercent);
        if(workspace is not null)
        {
            foreach(var window in workspace.Windows)_seenWindows.Add(WindowKey(window));
            _backend.MoveWindows(workspace.Windows,active);
        }
        return active;
    }

    // Validation is a separate non-mutating phase; rejected modes leave the
    // existing stream intact. Any failure after the write phase starts is fatal
    // to the lease, and the guard's finally path restores the original state.
    public DisplayGuardReply Resize(DisplayGuardResize request)
    {
        if (!_dynamic || _journal is not { Pending: null } journal)
            return new(false, "Dynamic resizing was not approved.");
        var current = _backend.Find(journal.Last);
        if (current is not { } state || !Same(state, journal.Last) || state.Active == 0 ||
            journal.Primary is { } workspace&&!WorkspaceCurrent(workspace,true))
            throw new InvalidOperationException("The display was changed locally; the lease is no longer valid.");
        var intended = state;
        intended.Mode = request.Mode;
        try { ValidateChange(state, intended, request.DpiPercent); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return new(false, ex.Message, state);
        }
        if (request.ValidateOnly) return new(true, "Display mode validated.", state);
        var actual = Transition(state, intended, request.DpiPercent);
        return new(true, "Display lease updated.", actual);
    }

    private static bool IsOwned(Journal journal, DisplayState current)
    {
        if (Same(journal.Last, current)) return true;
        if (journal.Pending is not { } pending) return false;
        if (journal.ObservedMode is { } observed)
            return Same(observed, current) ||
                observed.SameLayout(current) && journal.DpiTarget != 0 && current.DpiPercent == journal.DpiTarget;
        // The mode write may have completed immediately before the observed
        // state was persisted. Never accept a different target or position.
        return !journal.Last.SameLayout(pending) && current.SameLayout(pending, 1000);
    }

    public bool IsCurrent()
    {
        if (_journal is not { Pending: null } j) return _journal is null;
        return _backend.Find(j.Last) is { } current && Same(j.Last, current) &&
            (j.Primary is null||WorkspaceCurrent(j.Primary,current.Active!=0));
    }

    // Bring newly shown ordinary application windows into the remote
    // workspace once, only while the pointer is on that workspace. Existing
    // windows deliberately moved by a local user are never pulled back.
    public void MaintainWorkspace()
    {
        if(_journal is not {Pending:null,Primary:{ } workspace} j||!IsCurrent())return;
        var fresh=_backend.CaptureWindows().Where(w=>_seenWindows.Add(WindowKey(w))).ToArray();
        if(fresh.Length==0||!_backend.CursorOn(j.Last))return;
        var candidates=fresh.Where(w=>workspace.Leased.Any(d=>
            w.Screen.Left==d.X&&w.Screen.Top==d.Y&&w.Screen.Width==(int)d.Mode.Width&&w.Screen.Height==(int)d.Mode.Height))
            .Take(Math.Max(0,512-workspace.Windows.Length)).ToArray();
        if(candidates.Length==0)return;
        int dx=workspace.Original[0].X-workspace.Leased[0].X,dy=workspace.Original[0].Y-workspace.Leased[0].Y;
        var restore=candidates.Select(w=>WorkspaceWindows.ForOriginalLayout(w,dx,dy)).ToArray();
        Save(j with {Primary=workspace with{Windows=[..workspace.Windows,..restore]}});
        _backend.MoveWindows(candidates,j.Last);
    }

    public DisplayGuardReply Restore()
    {
        if (_journal is null && !File.Exists(_path))
        {
            // A crash before publishing the write-ahead journal cannot have
            // changed Windows. The abandoned staging file is not recoverable state.
            if (File.Exists(_path + ".new")) File.Delete(_path + ".new");
            return new(true, "No display recovery pending.");
        }
        try
        {
            if (_journal is null)
            {
                var file = new FileInfo(_path);
                if (file.Length is <= 0 or > 1024 * 1024) throw new InvalidDataException("Invalid display recovery journal size.");
                _journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(_path), DisplayGuardProtocol.Json)
                    ?? throw new InvalidDataException("Invalid display recovery journal.");
            }
            var j = _journal;
            if (j.Version is not (2 or 3) || (j.Version==3)!=(j.Primary is not null) ||
                j.Primary is { } ws && (j.Original.ManagedVirtual==0||j.Original.Active!=0||
                    ws.Original.Length is <1 or >16||ws.Original.Length!=ws.Leased.Length||ws.Windows.Length>512||
                    ws.Original.Any(x=>x.ManagedVirtual!=0||x.Active==0||!x.Mode.Valid)||
                    ws.Original.Count(x=>x.X==0&&x.Y==0)!=1||
                    ws.Original.Where((x,i)=>!x.SameTarget(ws.Leased[i])||!x.Mode.Matches(ws.Leased[i].Mode)||
                        ws.Leased[i].Active!=1||ws.Leased[i].DpiPercent!=x.DpiPercent||ws.Leased[i].Rotation!=x.Rotation||
                        (long)ws.Leased[i].X-x.X!=(long)ws.Leased[0].X-ws.Original[0].X||
                        (long)ws.Leased[i].Y-x.Y!=(long)ws.Leased[0].Y-ws.Original[0].Y||
                        (long)ws.Leased[i].X+ws.Leased[i].Mode.Width>0).Any()) ||
                !j.Original.SameTarget(j.Last) ||
                j.Original.Active > 1 || j.Last.Active > 1 ||
                j.Original.Active == 0 && j.Original.ManagedVirtual == 0 ||
                j.Original.Active != 0 && !j.Original.Mode.Valid ||
                j.Last.Active != 0 && !j.Last.Mode.Valid ||
                j.Pending is { } p && (!p.SameTarget(j.Original) || p.Active > 1 || p.Active != 0 && !p.Mode.Valid) ||
                j.ObservedMode is { } o && (j.Pending is not { } expected || !o.SameLayout(expected, 1000)))
                throw new InvalidDataException("Invalid display recovery identity or mode.");
            if (_backend.Find(j.Original) is not { } state)
            {
                if(j.Primary is { } workspace && WorkspaceCurrent(workspace,false))_backend.RestoreWindows(workspace.Windows);
                Clear(); return new(true, "Display device is no longer present; preserved current topology.");
            }
            if(Same(j.Original,state)&&j.Primary is { } interrupted&&j.Pending is not null&&WorkspaceLayout(interrupted,false))
                RestorePhysicalScale(interrupted,false);
            if (Same(j.Original, state) && (j.Primary is null||WorkspaceCurrent(j.Primary,false)))
            {
                if(j.Primary is { } workspace)_backend.RestoreWindows(workspace.Windows);
                Clear(); return new(true, "Original display configuration already active.");
            }
            if (!IsOwned(j, state) || j.Primary is { } primary&&!WorkspaceCurrent(primary,state.Active!=0)&&
                !(j.Pending is not null&&WorkspaceLayout(primary,state.Active!=0)))
            {
                Clear(); return new(true, "Local display changes were preserved.");
            }

            // Recovery is itself a journaled transaction, so a second crash
            // during rollback can be resumed without guessing the topology.
            var dpi = j.Original.Active != 0 && j.Original.DpiSupported != 0 ? j.Original.DpiPercent : 0;
            if (!state.SameLayout(j.Original))
            {
                if(j.Primary is { } workspace)ConfigureWorkspace(workspace,state,j.Original,false,j.Pending is not null);
                else _backend.Validate(state, j.Original.Mode, j.Original.X, j.Original.Y, j.Original.Active != 0);
            }
            var restored = Transition(state, j.Original, dpi,j.Pending is not null);
            if (!restored.SameLayout(j.Original, 1000) ||
                j.Original.Active != 0 && restored.DpiPercent != j.Original.DpiPercent)
                throw new InvalidOperationException("The original display mode or DPI could not be fully restored.");
            if(j.Primary is { } restoredWorkspace)
            {
                if(!WorkspaceCurrent(restoredWorkspace,false))
                    throw new InvalidOperationException("Original physical display topology was not restored.");
                _backend.RestoreWindows(restoredWorkspace.Windows);
            }
            Clear();
            return new(true, "Original display configuration restored.");
        }
        catch (Exception ex)
        {
            return new(false, "Display recovery requires local attention: " + ex.Message);
        }
    }
}

internal interface IDisplayLeaseBackend
{
    DisplayState? Find(DisplayState target);
    void Validate(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true);
    void Configure(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true);
    void SetDpi(DisplayState expected, uint percent);
    DisplayState[] ActivePhysical()=>throw new NotSupportedException();
    void Workspace(DisplayState expected,PhysicalMode mode,DisplayState[] before,DisplayState[] after,bool enabled,bool apply)=>throw new NotSupportedException();
    WorkspaceWindows.Snapshot[] CaptureWindows()=>[];
    void MoveWindows(WorkspaceWindows.Snapshot[] windows,DisplayState target){}
    void RestoreWindows(WorkspaceWindows.Snapshot[] windows){}
    bool CursorOn(DisplayState target)=>false;
}

internal sealed class NativeDisplayLeaseBackend : IDisplayLeaseBackend
{
    public DisplayState? Find(DisplayState target) => DisplayTopology.Find(target);
    public void Validate(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true) =>
        DisplayTopology.Validate(expected, mode, x, y, enabled);
    public void Configure(DisplayState expected, PhysicalMode mode, int x, int y, bool enabled = true) =>
        DisplayTopology.Configure(expected, mode, x, y, enabled);
    public void SetDpi(DisplayState expected, uint percent) => DisplayTopology.SetDpi(expected, percent);
    public DisplayState[] ActivePhysical()=>DisplayTopology.Read().Where(x=>x.Active!=0&&x.ManagedVirtual==0).ToArray();
    public void Workspace(DisplayState expected,PhysicalMode mode,DisplayState[] before,DisplayState[] after,bool enabled,bool apply)=>
        DisplayTopology.Workspace(expected,mode,before,after,enabled,apply);
    public WorkspaceWindows.Snapshot[] CaptureWindows()=>WorkspaceWindows.Capture();
    public void MoveWindows(WorkspaceWindows.Snapshot[] windows,DisplayState target)=>WorkspaceWindows.Move(windows,target);
    public void RestoreWindows(WorkspaceWindows.Snapshot[] windows)=>WorkspaceWindows.Restore(windows);
    public bool CursorOn(DisplayState target)=>WorkspaceWindows.CursorOn(target);
}
