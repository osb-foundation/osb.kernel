// Test-only stub for System.Runtime.CompilerServices.RuntimeExportAttribute.
// The kernel's NativeAOT build defines its own; the host test build needs a
// placeholder so [RuntimeExport] on DemoTaskMain/UserTaskMain compiles.
using System;

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal sealed class RuntimeExportAttribute : Attribute
    {
        public string EntryPoint { get; }
        public RuntimeExportAttribute(string entryPoint) => EntryPoint = entryPoint;
    }
}
