using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace HonorQuiet {
    // Shared across versions and install directories, scoped to this user and Windows session.
    internal sealed class SingleInstance : IDisposable {
        readonly Mutex mutex;
        readonly string windowProperty;
        readonly bool ownsMutex;
        public bool IsPrimary { get { return ownsMutex; } }
        public readonly int ActivationMessage;
        public static string Name {
            get { using(var user=WindowsIdentity.GetCurrent())return @"Local\HonorQuiet-M1050-UI-"+user.User.Value; }
        }
        delegate bool EnumWindow(IntPtr window,IntPtr parameter);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint RegisterWindowMessage(string text);
        [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool SetProp(IntPtr window,string name,IntPtr value);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetProp(IntPtr window,string name);
        [DllImport("user32.dll",SetLastError=true)] static extern bool EnumWindows(EnumWindow callback,IntPtr parameter);
        [DllImport("user32.dll",SetLastError=true)] static extern bool PostMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
        [DllImport("user32.dll",SetLastError=true)] static extern bool ChangeWindowMessageFilterEx(IntPtr window,int message,uint action,IntPtr filter);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint process);

        public SingleInstance(string name) {
            windowProperty=name+".Window";
            ActivationMessage=(int)RegisterWindowMessage(name+".Activate");
            if(ActivationMessage==0)throw new Win32Exception(Marshal.GetLastWin32Error(),"无法创建窗口唤回消息。");
            try {
                bool created;
                mutex=new Mutex(false,name,out created);
                try { ownsMutex=mutex.WaitOne(0); }
                catch(AbandonedMutexException) { ownsMutex=true; }
            } catch(UnauthorizedAccessException) {
                // A non-elevated launch can see an elevated owner's mutex using read/synchronize rights.
                mutex=Mutex.OpenExisting(name,MutexRights.Synchronize);
                ownsMutex=false;
            }
        }
        public void Attach(IntPtr window) {
            if(!IsPrimary)throw new InvalidOperationException("只有主窗口可以注册唤回入口。");
            // Permit only this no-payload activation message across elevation levels.
            if(!ChangeWindowMessageFilterEx(window,ActivationMessage,1,IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法启用已有窗口的唤回入口。");
            if(!SetProp(window,windowProperty,new IntPtr(1)))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法标记已有窗口。");
        }
        public bool ActivateExisting(int timeoutMilliseconds=3000) {
            var clock=Stopwatch.StartNew();
            do {
                IntPtr found=IntPtr.Zero;
                EnumWindows(delegate(IntPtr window,IntPtr ignored) {
                    if(GetProp(window,windowProperty)==new IntPtr(1)) {found=window;return false;}return true;
                },IntPtr.Zero);
                if(found!=IntPtr.Zero) {
                    uint process;GetWindowThreadProcessId(found,out process);AllowSetForegroundWindow(process);
                    return PostMessage(found,ActivationMessage,IntPtr.Zero,IntPtr.Zero);
                }
                Thread.Sleep(40);
            } while(clock.ElapsedMilliseconds<timeoutMilliseconds);
            return false;
        }
        public static bool WaitForPreviousUiExit(int processId,long startTicks,int timeoutMilliseconds=10000) {
            try {
                using(var previous=Process.GetProcessById(processId)) {
                    if(previous.StartTime.ToUniversalTime().Ticks!=startTicks)return true;
                    return previous.WaitForExit(timeoutMilliseconds);
                }
            } catch(ArgumentException) {return true;}
        }
        public void Dispose() {
            if(ownsMutex)mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
