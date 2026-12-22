using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Omnipotent.Services.HostControl
{
    /// <summary>
    /// Reads which web page has keyboard focus, through Windows UI Automation: the focused element's
    /// enclosing documents, whose value is their address in every major browser. The address bar, menus and
    /// other apps' windows are inside no such document, and a page title (which the page writes itself) is
    /// never trusted.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class FocusedPage
    {
        private const int ControlTypeProperty = 30003;
        private const int ValueProperty = 30045;
        private const int DocumentControlType = 50030;
        private const int MaxDepth = 400;

        /// <summary>
        /// Addresses of the documents the keyboard focus is inside, innermost first (a frame, then the page
        /// holding it). Empty when the focus is not in a web page or cannot be read. A browser builds its
        /// accessibility tree on the first question, so an empty answer is asked again for up to
        /// <paramref name="patience"/>.
        /// </summary>
        public static async Task<List<string>> ReadUrlsAsync(TimeSpan patience, CancellationToken ct)
        {
            var until = DateTime.UtcNow + patience;
            while (true)
            {
                List<string> urls;
                // A hung window can hold a UI Automation call for a long time; leave it behind then.
                try { urls = await Task.Run(ReadUrls, ct).WaitAsync(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException) { throw; }
                catch { urls = new List<string>(); }
                if (urls.Count > 0 || DateTime.UtcNow >= until) return urls;
                await Task.Delay(250, ct);
            }
        }

        internal static List<string> ReadUrls()
        {
            var automation = (IUIAutomation)new CUIAutomation();
            return automation.GetFocusedElement(out var focused) == 0 && focused != null
                ? DocumentUrls(automation, focused) : new List<string>();
        }

        private static List<string> DocumentUrls(IUIAutomation automation, IUIAutomationElement element)
        {
            var urls = new List<string>();
            if (automation.GetRawViewWalker(out var walker) != 0) return urls;
            IUIAutomationElement? at = element;
            for (int depth = 0; at != null; depth++)
            {
                // A chain that cannot be followed to its top could hide the real page, so it counts as unread.
                if (depth >= MaxDepth) return new List<string>();
                if (at.GetCurrentPropertyValue(ControlTypeProperty, out var type) == 0 && type is int t && t == DocumentControlType
                    && at.GetCurrentPropertyValue(ValueProperty, out var value) == 0 && value is string url && url.Length > 0)
                    urls.Add(url);
                if (walker.GetParentElement(at, out var parent) != 0) return new List<string>();
                at = parent;
            }
            return urls;
        }

        // Only the vtable slots up to the last method used are declared; the unused ones hold their place.
        [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
        private class CUIAutomation { }

        [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void CompareElements_(); void CompareRuntimeIds_(); void GetRootElement_(); void ElementFromHandle_(); void ElementFromPoint_();
            [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
            void GetRootElementBuildCache_(); void ElementFromHandleBuildCache_(); void ElementFromPointBuildCache_();
            void GetFocusedElementBuildCache_(); void CreateTreeWalker_(); void ControlViewWalker_(); void ContentViewWalker_();
            [PreserveSig] int GetRawViewWalker(out IUIAutomationTreeWalker walker);
        }

        [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus_(); void GetRuntimeId_(); void FindFirst_(); void FindAll_();
            void FindFirstBuildCache_(); void FindAllBuildCache_(); void BuildUpdatedCache_();
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? value);
        }

        [ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTreeWalker
        {
            [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement? parent);
        }
    }
}
