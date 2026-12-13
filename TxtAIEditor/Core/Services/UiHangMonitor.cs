using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace TxtAIEditor.Core.Services
{
    internal static class UiHangMonitor
    {
        // One probe for the shared dispatcher, regardless of how many windows are open.
        internal static async Task WatchAsync(DispatcherQueue dispatcher)
        {
            uint threadId = GetCurrentThreadId();
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!dispatcher.TryEnqueue(() => response.TrySetResult())) return;

                long start = Stopwatch.GetTimestamp();
                try
                {
                    await response.Task.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (response.Task.IsCompleted) continue;
                    if (!Debugger.IsAttached)
                    {
                        AppErrorHandler.Report(new TimeoutException(
                            $"UI dispatcher stalled for {Stopwatch.GetElapsedTime(start)}, " +
                            $"PID={Environment.ProcessId}, TID={threadId}, {DescribeWait(threadId)}"));
                    }
                    // Never flood a blocked dispatcher or log the same stall repeatedly.
                    await response.Task.ConfigureAwait(false);
                    Debug.WriteLine($"UI dispatcher recovered after {Stopwatch.GetElapsedTime(start)}");
                }
            }
        }

        private static string DescribeWait(uint threadId)
        {
            nint session = OpenThreadWaitChainSession(0, 0);
            if (session == 0) return $"WCT open error={Marshal.GetLastPInvokeError()}";
            try
            {
                const uint OutOfProcess = 1;
                uint count = 16; // WCT_MAX_NODE_COUNT
                var nodes = new WaitNode[count];
                if (!GetThreadWaitChain(session, 0, OutOfProcess, threadId, ref count, nodes, out bool cycle))
                    return $"WCT query error={Marshal.GetLastPInvokeError()}";

                var result = new StringBuilder($"cycle={cycle}");
                for (int i = 0; i < count; i++)
                {
                    var node = nodes[i];
                    result.Append($" -> {node.Type}({node.Status})");
                    if (node.Type == WaitType.Thread)
                        result.Append($" PID={node.ProcessId} TID={node.ThreadId}");
                }
                return result.ToString();
            }
            finally
            {
                CloseThreadWaitChainSession(session);
            }
        }

        private enum WaitType
        {
            CriticalSection = 1, SendMessage, Mutex, Alpc, Com, ThreadWait, ProcessWait,
            Thread, ComActivation, Unknown, SocketIo, SmbIo
        }

        // wct.h WAITCHAIN_NODE_INFO on x64. Omit lock names and other private data.
        [StructLayout(LayoutKind.Explicit, Size = 280)]
        private struct WaitNode
        {
            [FieldOffset(0)] public WaitType Type;
            [FieldOffset(4)] public uint Status;
            [FieldOffset(8)] public uint ProcessId;
            [FieldOffset(12)] public uint ThreadId;
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern nint OpenThreadWaitChainSession(uint flags, nint callback);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetThreadWaitChain(nint session, nuint context, uint flags,
            uint threadId, ref uint count, [Out] WaitNode[] nodes, out bool cycle);

        [DllImport("advapi32.dll")]
        private static extern void CloseThreadWaitChainSession(nint session);
    }
}
