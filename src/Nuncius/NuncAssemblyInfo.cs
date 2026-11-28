using System;
using Grasshopper.Kernel;

namespace Torquetum.Nuncius;

/// <summary>Supplies the plugin identity and display metadata registered with Grasshopper.</summary>
public sealed class NuncAssemblyInfo : GH_AssemblyInfo
{
    // Keep the assembly identity stable across builds.
    public override Guid Id => new("f0bf8097-ecaf-4858-b36d-f09790ae7cf5");

    internal const string PluginName = "Nuncius";

    public override string Name => PluginName;

    public override string Description => "Geometry and data tree exchange with Torquetum.";

    public override string AuthorName => "AveryTsai";
}
