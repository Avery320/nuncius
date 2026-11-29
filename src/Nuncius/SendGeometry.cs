using System;
using Grasshopper.Kernel;

namespace Torquetum.Nuncius;

/// <summary>Publishes the current Collection to a Project ID on demand.</summary>
public sealed class SendGeometry : NuncAsyncComponent
{
    private sealed record Target(ProjectSession Project, string Id);
    // Track receipt identity without keeping a previous geometry payload alive.
    private sealed record Attempt(Guid RequestId, WeakReference<GeometryCollection> Collection, bool Confirmed);

    private Target? _target;
    private Attempt? _attempt;

    public SendGeometry()
        : base("Send Geometry", "Send Geometry", "Send a Geometry Collection to a Project ID on demand.", "Exchange") { }

    public override Guid ComponentGuid => new("9d700ca8-b14a-4b59-b587-4d86490a705f");
    protected override System.Drawing.Bitmap Icon => ComponentIcons.Load("SendGeometry");

    protected override void RegisterInputParams(GH_InputParamManager manager)
    {
        manager.AddParameter(new NuncProjectParameter());
        manager.AddParameter(new NuncCollectionParameter());
        manager.AddTextParameter("ID", "ID", "Asterism can read the delivery using this ID.", GH_ParamAccess.item);
        manager.AddBooleanParameter("Send", "Send", "Connect a Grasshopper Button to send once per press.", GH_ParamAccess.item);
        for (var i = 0; i < 4; i++)
            manager[i].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager manager)
    {
        manager.AddTextParameter("Status", "Status", "Send status for the current geometry and target.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess data)
    {
        var document = OnPingDocument();
        var project = ConnectedProject(data, document);
        var id = ExchangeId(data, 2);
        var collection = SingleInput<NuncCollection>(data, 1)?.Value;
        var next = project != null && id != null ? new Target(project, id) : null;
        if (_target != next)
        {
            CancelRequest();
            _target = next;
            _attempt = null;
        }

        if (ButtonPressed(data, 3) && !IsPending && collection is { GeometryCount: > 0 }
            && next is { } target && CanUseProject(document, target.Project))
        {
            // Retry an unconfirmed send only while its target and immutable Collection are still current.
            var access = Failure?.UnconfirmedAccess;
            var resume = access != null && _attempt?.Collection.TryGetTarget(out var previous) == true
                && ReferenceEquals(previous, collection);
            var attempt = _attempt = resume ? _attempt!
                : new Attempt(Guid.NewGuid(), new WeakReference<GeometryCollection>(collection), false);
            var documentId = document.RuntimeID;
            StartRequest(document, target.Project, async cancellation =>
                {
                    await NuncClient.SendGeometryAsync(target.Project, documentId, target.Id, collection, attempt.RequestId,
                        resume ? access : null, cancellation)
                        .ConfigureAwait(false);
                    return attempt with { Confirmed = true };
                }, sent => _attempt = sent);
        }

        var status = project == null ? "Connect Project"
            : id == null ? "Set the exchange ID"
            : collection is not { GeometryCount: > 0 } ? "Connect Collection"
            : IsPending ? "Sending…"
            : _attempt is { Confirmed: true } sent && sent.Collection.TryGetTarget(out var sentCollection)
                && ReferenceEquals(sentCollection, collection) ? "Sent" : "Ready to send";
        var error = Failure?.Message;
        ReportStatus(data, 0, error ?? status, error);
    }

    protected override void ResetState()
    {
        _target = null;
        _attempt = null;
    }
}
