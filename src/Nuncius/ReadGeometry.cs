using System;
using Grasshopper.Kernel;

namespace Torquetum.Nuncius;

/// <summary>Adopts a pending Collection before acknowledging its publication.</summary>
public sealed class ReadGeometry : NuncAsyncComponent
{
    private sealed record Input(ProjectSession Project, string Id);

    private Input? _input;
    private GeometryCollection? _result;
    // Keep the revision for a separate acknowledgement retry after the Collection has been adopted.
    private GeometryDelivery? _confirmation;

    public ReadGeometry()
        : base("Read Geometry", "Read Geometry", "Read a Geometry Collection from an Asterism output on demand.", "Exchange") { }

    public override Guid ComponentGuid => new("aecf9292-0da8-4783-9ca6-2aeedf326acc");
    protected override System.Drawing.Bitmap Icon => ComponentIcons.Load("ReadGeometry");

    protected override void RegisterInputParams(GH_InputParamManager manager)
    {
        manager.AddParameter(new NuncProjectParameter());
        manager.AddTextParameter("ID", "ID", "Use the same ID on the Asterism Geometry Output.", GH_ParamAccess.item);
        manager.AddBooleanParameter("Read", "Read", "Connect a Grasshopper Button to read once per press.", GH_ParamAccess.item);
        manager[0].Optional = manager[1].Optional = manager[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager manager)
    {
        manager.AddParameter(new NuncCollectionParameter());
        manager.AddTextParameter("Status", "Status", "Latest read status.", GH_ParamAccess.item);
    }

    protected override void SolveInstance(IGH_DataAccess data)
    {
        var document = OnPingDocument();
        var project = ConnectedProject(data, document);
        var id = ExchangeId(data, 1);
        var next = project != null && id != null ? new Input(project, id) : null;
        // A previous result belongs only to the connection and ID that produced it.
        if (_input != next)
        {
            CancelRequest();
            _input = next;
            _result = null;
            _confirmation = null;
        }
        if (ButtonPressed(data, 2) && !IsPending && next is { } input && CanUseProject(document, input.Project))
        {
            if (_confirmation is { } previous) Confirm(document, input.Project, previous);
            else
            {
                var documentId = document.RuntimeID;
                StartRequest(document, input.Project,
                    cancellation => NuncClient.ReadGeometryAsync(input.Project, documentId, input.Id, cancellation),
                    delivery =>
                    {
                        // Own the Collection locally before the Project can release its pending copy.
                        _result = delivery.Collection;
                        Confirm(document, input.Project, delivery);
                    });
            }
        }
        if (_result is { } result)
            data.SetData(0, new NuncCollection(result));

        var status = project == null ? "Connect Project"
            : id == null ? "Set the Geometry Output ID"
            : IsPending ? "Reading…"
            : _result != null ? "Received" : "Ready to read";
        var error = Failure?.Message;
        ReportStatus(data, 1, error ?? status, error);
    }

    private void Confirm(GH_Document document, ProjectSession project, GeometryDelivery delivery)
    {
        _confirmation = delivery;
        // An acknowledgement failure belongs to this delivery. Keep the shared connection and local result available.
        StartRequest(document, null, async cancellation =>
        {
            await NuncClient.AcknowledgeAsync(project, document.RuntimeID, delivery, cancellation).ConfigureAwait(false);
            return true;
        }, _ => _confirmation = null);
    }

    protected override void ResetState()
    {
        _input = null;
        _result = null;
        _confirmation = null;
    }
}
