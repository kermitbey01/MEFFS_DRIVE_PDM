using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace PdmBridge.SwAddin.Interop
{
    /// <summary>
    /// Official SOLIDWORKS ISwAddin COM interface (swpublished.tlb IID: DACFB30A-0B98-11D5-AF25-00C04F6035DF).
    /// Defining this with ComImport allows building without redistributing proprietary SOLIDWORKS DLLs.
    /// </summary>
    [ComImport]
    [Guid("DACFB30A-0B98-11D5-AF25-00C04F6035DF")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface ISwAddin
    {
        [DispId(1)]
        bool ConnectToSW([MarshalAs(UnmanagedType.IDispatch)] object ThisSW, int Cookie);

        [DispId(2)]
        bool DisconnectFromSW();
    }

    public static class SwHostHelper
    {
        public static string? GetActiveDocumentPath(object? swAppObj)
        {
            if (swAppObj == null)
                return null;

            try
            {
                dynamic swApp = swAppObj;
                dynamic? activeDoc = swApp.ActiveDoc;
                if (activeDoc == null)
                    return null;

                string? path = activeDoc.GetPathName();
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            catch
            {
                return null;
            }
        }

        public static IReadOnlyList<string> GetDocumentDependencies(object? swAppObj, string? docPath)
        {
            var result = new List<string>();
            if (swAppObj == null || string.IsNullOrWhiteSpace(docPath))
                return result;

            try
            {
                dynamic swApp = swAppObj;
                // GetDocumentDependencies2 returns string array: [name1, path1, name2, path2, ...]
                object? rawDeps = swApp.GetDocumentDependencies2(docPath, true, true, false);
                if (rawDeps is string[] arr && arr.Length >= 2)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < arr.Length; i += 2)
                    {
                        var depPath = arr[i];
                        if (!string.IsNullOrWhiteSpace(depPath) && File.Exists(depPath) && seen.Add(depPath))
                        {
                            result.Add(depPath);
                        }
                    }
                }
            }
            catch
            {
                // Ignore if document has no dependencies or API call unsupported for doc type
            }

            return result;
        }

        public static void SetActiveDocumentReadOnly(object? swAppObj, bool readOnly)
        {
            if (swAppObj == null)
                return;

            try
            {
                dynamic swApp = swAppObj;
                dynamic? activeDoc = swApp.ActiveDoc;
                if (activeDoc != null)
                {
                    activeDoc.SetReadOnlyState(readOnly);
                }
            }
            catch
            {
            }
        }

        public static void ReloadActiveDocument(object? swAppObj, string docPath, bool readOnly)
        {
            if (swAppObj == null || string.IsNullOrWhiteSpace(docPath))
                return;

            try
            {
                dynamic swApp = swAppObj;
                dynamic? activeDoc = swApp.ActiveDoc;
                if (activeDoc != null)
                {
                    // swReloadOption_e.swReloadOption_DontPrompt = 1
                    activeDoc.ReloadOrReplace(readOnly, docPath, true);
                }
            }
            catch
            {
            }
        }
    }
}
