using System;
using System.Runtime.InteropServices;

namespace TxtAIEditor.Controls
{
    internal sealed partial class AgentBrowserAccessibilityService
    {
        private static readonly Guid CUiAutomation8ClassId = new("E22AD333-B25F-460C-83D0-0581107395C9");
        private static readonly Guid IUiAutomation2Id = new("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A");

        public string? TryClickDirect(string elementRef, IntPtr window)
        {
            return WithResolvedElement(elementRef, window, (element, data) => TryClickElementDirect(element));
        }

        private string? TryClickElementDirect(IUIAutomationElement element)
        {
            // A failed action may already have changed the application. Never retry
            // it with another pattern or physical input after dispatch.
            if (TryUsePattern<IUIAutomationInvokePattern>(element, 10000, pattern =>
                Dispatch(() => pattern.Invoke()), out _))
            {
                return "InvokePattern.Invoke";
            }

            if (TryUsePattern<IUIAutomationTogglePattern>(element, 10015, pattern =>
                Dispatch(() => pattern.Toggle()), out _))
            {
                return "TogglePattern.Toggle";
            }

            if (TryUsePattern<IUIAutomationSelectionItemPattern>(element, 10010, pattern =>
                Dispatch(() => pattern.Select()), out _))
            {
                return "SelectionItemPattern.Select";
            }

            if (TryUsePattern<IUIAutomationExpandCollapsePattern>(element, 10005, pattern =>
            {
                ThrowIfFailed(pattern.GetCurrentExpandCollapseState(out int state));
                if (state == 3) // LeafNode has no disclosure action.
                {
                    return false;
                }

                return Dispatch(() => state == 1 ? pattern.Collapse() : pattern.Expand());
            }, out bool expanded) && expanded)
            {
                return "ExpandCollapsePattern";
            }

            if (TryUsePattern<IUIAutomationLegacyIAccessiblePattern>(element, 10018, pattern =>
            {
                ThrowIfFailed(pattern.GetCurrentDefaultAction(out string action));
                return !string.IsNullOrWhiteSpace(action) && Dispatch(() => pattern.DoDefaultAction());
            }, out bool invoked) && invoked)
            {
                return "LegacyIAccessiblePattern.DoDefaultAction";
            }

            return null;
        }

        public DirectValueWriteResult? TrySetValueDirect(string elementRef, IntPtr window, string value)
        {
            return WithResolvedElement(elementRef, window, (element, data) => TrySetElementValueDirect(element, value));
        }

        public Action PrepareSubmitAction(string submitRef, IntPtr window)
        {
            AccessibilityRef entry = GetLiveReference(submitRef, window);
            UseSubmitTarget(dispatch: false);
            return () => UseSubmitTarget(dispatch: true);

            void UseSubmitTarget(bool dispatch)
            {
                // SetValue invalidates the snapshot ref table. Re-resolve this exact
                // target from the same window before using it again in the same call.
                WithResolvedElement(submitRef, window, entry, (element, data) =>
                {
                    if (data.IsOffscreen || data.Role is not ("button" or "hyperlink") ||
                        !TryUsePattern<IUIAutomationInvokePattern>(element, 10000,
                            pattern => !dispatch || Dispatch(() => pattern.Invoke()), out _))
                    {
                        throw new InvalidOperationException($"submitRef '{submitRef}' must identify a visible, enabled button or link that supports InvokePattern.");
                    }

                    return true;
                });
            }
        }

        public IntPtr ResolveNativeHandle(string elementRef, IntPtr window) =>
            WithResolvedElement(elementRef, window, (element, _) =>
            {
                ThrowIfFailed(element.GetCurrentNativeWindowHandle(out IntPtr handle));
                return handle;
            });

        public (bool Focusable, bool HasFocus) ReadKeyboardFocusState(string elementRef, IntPtr window) =>
            WithResolvedElement(elementRef, window, (element, data) =>
            {
                if (!data.IsKeyboardFocusable)
                {
                    return (Focusable: false, HasFocus: false);
                }

                try
                {
                    return element.GetCurrentHasKeyboardFocus(out int hasFocus) >= 0
                        ? (Focusable: true, HasFocus: hasFocus != 0)
                        : (Focusable: false, HasFocus: false);
                }
                catch (Exception ex) when (ex is COMException or InvalidComObjectException)
                {
                    return (Focusable: false, HasFocus: false);
                }
            });

        public bool TryScrollDirect(string elementRef, IntPtr window, int deltaX, int deltaY)
        {
            return WithResolvedElement(elementRef, window, (element, _) =>
                TryUsePattern<IUIAutomationScrollPattern>(element, 10004, pattern =>
                {
                    ThrowIfFailed(pattern.GetCurrentHorizontallyScrollable(out int horizontal));
                    ThrowIfFailed(pattern.GetCurrentVerticallyScrollable(out int vertical));
                    if ((deltaX != 0 && horizontal == 0) || (deltaY != 0 && vertical == 0))
                    {
                        return false;
                    }

                    int horizontalSteps = (int)Math.Ceiling(Math.Abs(deltaX / 120.0));
                    int verticalSteps = (int)Math.Ceiling(Math.Abs(deltaY / 120.0));
                    for (int step = 0; step < Math.Max(horizontalSteps, verticalSteps); step++)
                    {
                        ScrollAmount x = step >= horizontalSteps ? ScrollAmount.NoAmount :
                            deltaX < 0 ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement;
                        ScrollAmount y = step >= verticalSteps ? ScrollAmount.NoAmount :
                            deltaY > 0 ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement;
                        Dispatch(() => pattern.Scroll(x, y));
                    }

                    return true;
                }, out bool scrolled) && scrolled);
        }

        private DirectValueWriteResult? TrySetElementValueDirect(IUIAutomationElement element, string value)
        {
            bool valueVerified = false;
            bool supported = TryUsePattern<IUIAutomationValuePattern>(element, 10002, pattern =>
            {
                ThrowIfFailed(pattern.GetCurrentIsReadOnly(out int readOnly));
                if (readOnly != 0)
                {
                    throw new InvalidOperationException("The referenced UIA value is read-only. No physical input was sent.");
                }

                Dispatch(() => pattern.SetValue(value));
                // SetValue success and readback verification are separate outcomes.
                // Providers may format numbers/units, publish a stale value, or replace
                // the element after applying the write. None proves the write failed.
                try
                {
                    valueVerified = pattern.GetCurrentValue(out string actual) >= 0 &&
                        string.Equals(value, actual, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is COMException or InvalidComObjectException)
                {
                    // The caller still returns a fresh snapshot for inspection.
                }

                return true;
            }, out _);
            return supported ? new DirectValueWriteResult(valueVerified) : null;
        }

        internal readonly record struct DirectValueWriteResult(bool ValueVerified);

        private bool Dispatch(Func<int> action)
        {
            // Invalidate refs before invoking: even a COM failure may follow a mutation.
            _elementsByRef.Clear();
            int result = action();
            if (result < 0)
            {
                throw new InvalidOperationException(
                    $"UIA action failed (0x{result:X8}). It may have been applied. Inspect a fresh snapshot before retrying.");
            }

            return true;
        }

        private static bool TryUsePattern<T>(IUIAutomationElement element, int patternId,
            Func<T, bool> action, out bool result) where T : class
        {
            result = false;
            Guid interfaceId = typeof(T).GUID;
            IntPtr pointer = IntPtr.Zero;
            object? patternObject = null;
            try
            {
                int status = element.GetCurrentPatternAs(patternId, ref interfaceId, out pointer);
                // Only an unsupported pattern permits a fallback. A provider failure
                // may follow a mutation, so it must not trigger a second action.
                if (status == unchecked((int)0x80040204) || status == unchecked((int)0x80004002))
                {
                    return false; // UIA_E_NOTSUPPORTED / E_NOINTERFACE
                }

                ThrowIfFailed(status);
                if (pointer == IntPtr.Zero)
                {
                    return false;
                }

                patternObject = Marshal.GetObjectForIUnknown(pointer);
                result = action((T)patternObject);
                return true;
            }
            finally
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.Release(pointer);
                }

                ReleaseComObject(patternObject);
            }
        }

        private AccessibilityRef GetLiveReference(string elementRef, IntPtr window)
        {
            if (!_elementsByRef.TryGetValue(elementRef, out AccessibilityRef? entry) ||
                entry.Generation != _generation)
            {
                throw ReferenceError(elementRef, "is not in the latest snapshot or search");
            }
            if (entry.Window != window)
            {
                throw ReferenceError(elementRef, "belongs to a different window");
            }
            if (entry.IsAmbiguous)
            {
                throw ReferenceError(elementRef, "is ambiguous in the snapshot");
            }
            if (entry.RuntimeId.Length == 0)
            {
                throw ReferenceError(elementRef, "has no verifiable UIA runtime ID");
            }

            return entry;
        }

        private T WithResolvedElement<T>(string elementRef, IntPtr window,
            Func<IUIAutomationElement, ElementData, T> action) =>
            WithResolvedElement(elementRef, window, GetLiveReference(elementRef, window), action);

        private T WithResolvedElement<T>(string elementRef, IntPtr window, AccessibilityRef entry,
            Func<IUIAutomationElement, ElementData, T> action)
        {
            int initializationResult = CoInitializeEx(IntPtr.Zero, 0);
            bool shouldUninitialize = initializationResult >= 0;
            if (initializationResult < 0 && initializationResult != RpcEChangedMode)
            {
                Marshal.ThrowExceptionForHR(initializationResult);
            }

            object? automationObject = null;
            IUIAutomationElement? root = null;
            IUIAutomationElement? match = null;
            try
            {
                automationObject = Activator.CreateInstance(Type.GetTypeFromCLSID(CUiAutomation8ClassId, true)!)
                    ?? throw new InvalidOperationException("Windows UI Automation could not be initialized.");
                DisableAutomaticFocus(automationObject);
                var automation = (IUIAutomation)automationObject;
                ThrowIfFailed(automation.ElementFromHandle(window, out root));
                if (root == null)
                {
                    throw ReferenceError(elementRef, "has no accessible window root");
                }

                match = FindUniqueElement(automation, root, entry, elementRef);
                if (!TryReadElement(match, out ElementData current))
                {
                    throw ReferenceError(elementRef, "could not be read before dispatch");
                }
                if (current.ProcessId != entry.ProcessId || BuildIdentity(window, current, string.Empty) != entry.Identity)
                {
                    throw ReferenceError(elementRef, "changed identity since the snapshot");
                }
                if (!current.IsEnabled)
                {
                    throw ReferenceError(elementRef, "is disabled");
                }

                return action(match, current);
            }
            finally
            {
                ReleaseComObject(match);
                ReleaseComObject(root);
                ReleaseComObject(automationObject);
                if (shouldUninitialize)
                {
                    CoUninitialize();
                }
            }
        }

        private static unsafe void DisableAutomaticFocus(object automation)
        {
            IntPtr unknown = Marshal.GetIUnknownForObject(automation);
            IntPtr automation2 = IntPtr.Zero;
            try
            {
                ThrowIfFailed(Marshal.QueryInterface(unknown, in IUiAutomation2Id, out automation2));
                // IUIAutomation2 appends get_AutoSetFocus and put_AutoSetFocus to the
                // IUIAutomation vtable. Use the SDK slot to keep the partial COM interface.
                const int putAutoSetFocusSlot = 59;
                IntPtr* vtable = *(IntPtr**)automation2;
                var putAutoSetFocus = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[putAutoSetFocusSlot];
                ThrowIfFailed(putAutoSetFocus(automation2, 0));
            }
            finally
            {
                if (automation2 != IntPtr.Zero)
                {
                    Marshal.Release(automation2);
                }

                Marshal.Release(unknown);
            }
        }

        private static IUIAutomationElement FindUniqueElement(IUIAutomation automation, IUIAutomationElement root,
            AccessibilityRef entry, string elementRef)
        {
            // Filter inside UIA. Snapshot traversal limits must never determine whether a ref is valid.
            const int treeScopeSubtree = 7;
            IUIAutomationCondition? condition = null;
            IUIAutomationElementArray? matches = null;
            try
            {
                ThrowIfFailed(automation.CreatePropertyCondition(UiaRuntimeIdPropertyId, entry.RuntimeId, out condition));
                if (condition == null)
                {
                    throw ReferenceError(elementRef, "could not create a runtime ID filter");
                }

                ThrowIfFailed(root.FindAll(treeScopeSubtree, condition, out matches));
                if (matches == null)
                {
                    throw ReferenceError(elementRef, "returned no UIA result set");
                }

                ThrowIfFailed(matches.get_Length(out int count));
                if (count == 0)
                {
                    throw ReferenceError(elementRef, "is stale (runtime ID no longer in this window)");
                }
                if (count != 1)
                {
                    throw ReferenceError(elementRef, $"is ambiguous ({count} runtime ID matches)");
                }

                ThrowIfFailed(matches.GetElement(0, out IUIAutomationElement? match));
                return match ?? throw ReferenceError(elementRef, "disappeared during validation");
            }
            catch (COMException ex)
            {
                throw ReferenceError(elementRef, $"failed UIA lookup (0x{ex.HResult:X8})");
            }
            finally
            {
                ReleaseComObject(matches);
                ReleaseComObject(condition);
            }
        }

        private static InvalidOperationException ReferenceError(string elementRef, string reason) => new(
            $"Accessibility ref '{elementRef}' {reason}. Request a fresh snapshot or search. No input was sent to this ref.");

        [ComImport, Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            [PreserveSig] int Invoke();
        }

        [ComImport, Guid("94CF8058-9B8D-4AB9-8BFD-4CD0A33C8C70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTogglePattern
        {
            [PreserveSig] int Toggle();
        }

        [ComImport, Guid("A8EFA66A-0FDA-421A-9194-38021F3578EA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationSelectionItemPattern
        {
            [PreserveSig] int Select();
        }

        [ComImport, Guid("619BE086-1F4E-4EE4-BAFA-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationExpandCollapsePattern
        {
            [PreserveSig] int Expand();
            [PreserveSig] int Collapse();
            [PreserveSig] int GetCurrentExpandCollapseState(out int state);
        }

        [ComImport, Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationValuePattern
        {
            [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string value);
            [PreserveSig] int GetCurrentValue([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentIsReadOnly(out int readOnly);
        }

        private enum ScrollAmount { LargeDecrement, SmallDecrement, NoAmount, LargeIncrement, SmallIncrement }

        [ComImport, Guid("88F4D42A-E881-459D-A77C-73BBBB7E02DC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationScrollPattern
        {
            [PreserveSig] int Scroll(ScrollAmount horizontal, ScrollAmount vertical);
            [PreserveSig] int SetScrollPercent(double horizontal, double vertical);
            [PreserveSig] int GetCurrentHorizontalScrollPercent(out double percent);
            [PreserveSig] int GetCurrentVerticalScrollPercent(out double percent);
            [PreserveSig] int GetCurrentHorizontalViewSize(out double size);
            [PreserveSig] int GetCurrentVerticalViewSize(out double size);
            [PreserveSig] int GetCurrentHorizontallyScrollable(out int scrollable);
            [PreserveSig] int GetCurrentVerticallyScrollable(out int scrollable);
        }

        [ComImport, Guid("828055AD-355B-4435-86D5-3B51C14A9B1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationLegacyIAccessiblePattern
        {
            [PreserveSig] int Select(int flags);
            [PreserveSig] int DoDefaultAction();
            [PreserveSig] int SetValue([MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int GetCurrentChildId(out int childId);
            [PreserveSig] int GetCurrentName([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentValue([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentDescription([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentRole(out uint role);
            [PreserveSig] int GetCurrentState(out uint state);
            [PreserveSig] int GetCurrentHelp([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentKeyboardShortcut([MarshalAs(UnmanagedType.BStr)] out string value);
            [PreserveSig] int GetCurrentSelection(out IntPtr selection);
            [PreserveSig] int GetCurrentDefaultAction([MarshalAs(UnmanagedType.BStr)] out string value);
        }
    }
}
