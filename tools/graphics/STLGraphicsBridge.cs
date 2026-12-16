using System;
using System.Globalization;
using System.Runtime.InteropServices;
using G = STL_Graphics.STL_Graphics;

namespace STLGraphicsBridge
{
    public static class Bootstrap
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int Dispatcher(int opcode, IntPtr text, IntPtr args, int count, out double result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void Register(IntPtr dispatch);
        // The CLR must keep the reverse P/Invoke thunk alive until process exit.
        private static readonly Dispatcher Root = Dispatch;

        public static int Initialize(string address)
        {
            try
            {
                var pointer = new IntPtr(long.Parse(address, CultureInfo.InvariantCulture));
                var register = (Register)Marshal.GetDelegateForFunctionPointer(pointer, typeof(Register));
                register(Marshal.GetFunctionPointerForDelegate(Root));
                return 0;
            }
            catch (Exception error)
            {
                try { Console.Error.WriteLine(error); } catch { }
                return Marshal.GetHRForException(error);
            }
        }

        private static int Dispatch(int opcode, IntPtr text, IntPtr args, int count, out double result)
        {
            result = 0;
            try
            {
                if (count < 0 || count > 12 || (count != 0 && args == IntPtr.Zero))
                    throw new ArgumentException("Invalid graphics argument buffer.");
                double[] a = new double[count];
                if (count != 0) Marshal.Copy(args, a, 0, count);
                switch (opcode)
                {
                    case 0:
                        Require(count, 2);
                        G.Create(Marshal.PtrToStringUni(text), checked((int)a[0]), checked((int)a[1]));
                        break;
                    case 1:
                        Require(count, 2);
                        G.Create3D(Marshal.PtrToStringUni(text), checked((int)a[0]), checked((int)a[1]));
                        break;
                    case 2:
                        Require(count, 0);
                        G.PollEvents();
                        break;
                    case 3:
                        Require(count, 0);
                        result = G.ShouldClose() ? 1 : 0;
                        break;
                    case 4:
                        Require(count, 0);
                        result = G.GetDeltaTime();
                        break;
                    case 5:
                        Require(count, 1);
                        result = G.KeyDown(checked((int)a[0])) ? 1 : 0;
                        break;
                    case 6:
                        Require(count, 3);
                        G.BeginFrame(a[0], a[1], a[2]);
                        break;
                    case 7:
                        Require(count, 3);
                        G.BeginFrame3D(a[0], a[1], a[2]);
                        break;
                    case 8:
                        Require(count, 0);
                        G.EndFrame();
                        break;
                    case 9:
                        Require(count, 7);
                        G.DrawRectangle(a[0], a[1], a[2], a[3], a[4], a[5], a[6]);
                        break;
                    case 10:
                        Require(count, 3);
                        G.SetPerspective(a[0], a[1], a[2]);
                        break;
                    case 11:
                        Require(count, 6);
                        G.SetCamera(a[0], a[1], a[2], a[3], a[4], a[5]);
                        break;
                    case 12:
                        Require(count, 3);
                        G.MoveCamera(a[0], a[1], a[2]);
                        break;
                    case 13:
                        Require(count, 12);
                        G.DrawCube(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11]);
                        break;
                    case 14:
                        Require(count, 10);
                        G.DrawLine3D(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9]);
                        break;
                    case 15:
                        Require(count, 8);
                        G.DrawLine(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7]);
                        break;
                    case 16:
                        Require(count, 7);
                        G.DrawCircle(a[0], a[1], a[2], a[3], a[4], a[5], checked((int)a[6]));
                        break;
                    case 17:
                        Require(count, 0);
                        G.Close();
                        break;
                    default: throw new ArgumentException("Unknown graphics operation.");
                }
                return 0;
            }
            catch (Exception error)
            {
                try { Console.Error.WriteLine(error); } catch { }
                return Marshal.GetHRForException(error);
            }
        }

        private static void Require(int actual, int expected)
        {
            if (actual != expected) throw new ArgumentException("Incorrect graphics argument count.");
        }
    }
}
