// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;

namespace RevitGAD;

// Only Revit calls Execute. A modeless pane or HTTP worker may raise the event from any thread.
internal sealed class HostQueue : IExternalEventHandler
{
    private static readonly object Gate = new();
    private static ExternalEvent signal;
    private static McpDispatch pending;
    private static UIApplication current;
    public static bool Pending { get { lock (Gate) return pending?.Pending == true; } }
    public static void Start() => signal = ExternalEvent.Create(new HostQueue());

    public static async Task<string> Run(Func<UIApplication, string> action, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var item = new McpDispatch(() => Task.FromResult(action(current)));
        lock (Gate)
        {
            if (signal == null || pending != null) throw new InvalidOperationException("Revit is busy or closing.");
            pending = item;
            try
            {
                var result = signal.Raise();
                if (result != ExternalEventRequest.Accepted && result != ExternalEventRequest.Pending)
                    item.CancelBeforeStart("Revit could not accept this request.");
            }
            catch { pending = null; throw; }
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var registration = timeout.Token.Register(() => item.CancelBeforeStart("Request cancelled before Revit executed it."));
            return await item.Completion.ConfigureAwait(false);
        }
        finally { lock (Gate) if (ReferenceEquals(pending, item)) pending = null; }
    }

    public void Execute(UIApplication app)
    {
        McpDispatch item;
        lock (Gate) item = pending;
        current = app;
        try { item?.TryStart(); }
        finally { current = null; }
    }

    public string GetName() => "RevitGAD model access";
    public static void Close()
    {
        lock (Gate)
        {
            pending?.CancelBeforeStart("Revit is closing.");
            signal?.Dispose();
            signal = null;
        }
    }
}
