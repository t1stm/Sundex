using System.Runtime.CompilerServices;
using Sundex.Engine.AssetManagement;
using Sundex.Markup.Legacy;
using Xunit.Sdk;
using Xunit.v3;

[assembly: SundexAssets]

// UIContext's mock providers are shared between tests in the process.
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Sundex.Components.Tests;

internal static class LegacyMarkupSetup
{
    [ModuleInitializer]
    internal static void Register() => CSharp.Register();
}
