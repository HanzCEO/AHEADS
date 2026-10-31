using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MissionGunner.Voice
{
    /// <summary>A hardware GPU as DXGI lists it; Index is the device id DirectML takes.</summary>
    internal sealed class Adapter
    {
        public int Index;
        public string Name;
        public uint VendorId;
        public long DedicatedMemory;

        public override string ToString()
        {
            return Index + ": " + Name + " (" + DedicatedMemory / (1024 * 1024) + " MB dedicated)";
        }
    }

    /// <summary>
    /// The machine's hardware GPUs in DXGI order (IDXGIFactory1.EnumAdapters1), which is the order
    /// ONNX Runtime's DirectML device ids follow.
    /// </summary>
    internal static class Adapters
    {
        private const uint SoftwareAdapter = 2; // DXGI_ADAPTER_FLAG_SOFTWARE

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        // Only the vtable slots up to the ones used are declared, in vtable order.
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumAdapters();
            void MakeWindowAssociation();
            void GetWindowAssociation();
            void CreateSwapChain();
            void CreateSoftwareAdapter();
            [PreserveSig]
            int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumOutputs();
            void GetDesc();
            void CheckInterfaceSupport();
            [PreserveSig]
            int GetDesc1(out AdapterDesc1 desc);
        }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);

        internal static List<Adapter> List()
        {
            var result = new List<Adapter>();
            var iid = typeof(IDXGIFactory1).GUID;
            IDXGIFactory1 factory;
            if (CreateDXGIFactory1(ref iid, out factory) != 0)
            {
                return result;
            }

            try
            {
                for (uint i = 0; ; i++)
                {
                    IDXGIAdapter1 adapter;
                    if (factory.EnumAdapters1(i, out adapter) != 0)
                    {
                        break; // DXGI_ERROR_NOT_FOUND: no more adapters
                    }

                    AdapterDesc1 desc;
                    if (adapter.GetDesc1(out desc) == 0 && (desc.Flags & SoftwareAdapter) == 0)
                    {
                        result.Add(new Adapter
                        {
                            Index = (int)i,
                            Name = desc.Description,
                            VendorId = desc.VendorId,
                            DedicatedMemory = (long)desc.DedicatedVideoMemory.ToUInt64()
                        });
                    }

                    Marshal.ReleaseComObject(adapter);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }

            return result;
        }
    }
}
