// Native x64 facade for the existing managed STL_Graphics assembly.
// CLR is initialized once, outside DllMain. The managed delegate is rooted
// for the lifetime of the process; all OpenTK calls stay on the caller thread.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cwchar>
#include <string>

extern "C" HRESULT WINAPI StlManagedInvoke(LPCWSTR, LPCWSTR, LPCWSTR,
    LPCWSTR, unsigned char*) noexcept;

namespace {
using Dispatch = int (WINAPI*)(int, LPCWSTR, const double*, int, double*);
Dispatch dispatch = nullptr;
DWORD ownerThread = 0;

void WINAPI RegisterDispatch(Dispatch value) { dispatch = value; }

__declspec(noreturn) void Fail(LPCWSTR reason, long code)
{
    wchar_t message[512];
    swprintf_s(message, _countof(message), L"%ls\nCode: 0x%08lX\nSee console output for managed exceptions.", reason, static_cast<unsigned long>(code));
    OutputDebugStringW(message);
    MessageBoxW(nullptr, message, L"STL graphics bridge", MB_OK | MB_ICONERROR);
    ExitProcess(1);
}

void EnsureDispatch()
{
    DWORD current = GetCurrentThreadId();
    if (ownerThread != 0 && ownerThread != current)
        Fail(L"Graphics calls must stay on the original thread.", E_FAIL);
    if (dispatch) return;
    ownerThread = current;
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
        GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&RegisterDispatch), &module))
        Fail(L"Cannot locate graphics bridge.", HRESULT_FROM_WIN32(GetLastError()));
    wchar_t filename[32768];
    DWORD count = GetModuleFileNameW(module, filename, _countof(filename));
    if (!count || count >= _countof(filename)) Fail(L"Cannot resolve bridge directory.", E_FAIL);
    std::wstring path(filename, count);
    auto slash = path.find_last_of(L"\\/");
    if (slash == std::wstring::npos) Fail(L"Cannot resolve bridge directory.", E_FAIL);
    path.resize(slash + 1);
    path += L"STLGraphicsManaged.dll";
    wchar_t address[32];
    swprintf_s(address, _countof(address), L"%lld", static_cast<long long>(reinterpret_cast<INT_PTR>(&RegisterDispatch)));
    DWORD value = 0;
    HRESULT hr = StlManagedInvoke(path.c_str(), L"STLGraphicsBridge.Bootstrap", L"Initialize",
        address, reinterpret_cast<unsigned char*>(&value));
    if (FAILED(hr) || value != 0 || !dispatch)
        Fail(L"Cannot initialize managed graphics. Check STLGraphicsManaged.dll, STL_Graphics.dll, OpenTK.dll and .NET Framework 4.x.", FAILED(hr) ? hr : static_cast<long>(value ? value : E_FAIL));
}

double Invoke(int opcode, LPCWSTR text, const double* args, int count)
{
    EnsureDispatch();
    double result = 0;
    int status = dispatch(opcode, text, args, count, &result);
    if (status != 0) Fail(L"A managed graphics call failed.", status);
    return result;
}
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsCreate(LPCWSTR p0, int p1, int p2)
{
    const double args[] = { static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(0, p0, args, 2);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsCreate3D(LPCWSTR p0, int p1, int p2)
{
    const double args[] = { static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(1, p0, args, 2);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsPollEvents()
{
    Invoke(2, nullptr, nullptr, 0);
}

extern "C" __declspec(dllexport) int WINAPI StlGraphicsShouldClose()
{
    return static_cast<int>(Invoke(3, nullptr, nullptr, 0));
}

extern "C" __declspec(dllexport) double WINAPI StlGraphicsGetDeltaTime()
{
    return Invoke(4, nullptr, nullptr, 0);
}

extern "C" __declspec(dllexport) int WINAPI StlGraphicsKeyDown(int p0)
{
    const double args[] = { static_cast<double>(p0) };
    return static_cast<int>(Invoke(5, nullptr, args, 1));
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsBeginFrame(double p0, double p1, double p2)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(6, nullptr, args, 3);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsBeginFrame3D(double p0, double p1, double p2)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(7, nullptr, args, 3);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsEndFrame()
{
    Invoke(8, nullptr, nullptr, 0);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsDrawRectangle(double p0, double p1, double p2, double p3, double p4, double p5, double p6)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5), static_cast<double>(p6) };
    Invoke(9, nullptr, args, 7);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsSetPerspective(double p0, double p1, double p2)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(10, nullptr, args, 3);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsSetCamera(double p0, double p1, double p2, double p3, double p4, double p5)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5) };
    Invoke(11, nullptr, args, 6);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsMoveCamera(double p0, double p1, double p2)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2) };
    Invoke(12, nullptr, args, 3);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsDrawCube(double p0, double p1, double p2, double p3, double p4, double p5, double p6, double p7, double p8, double p9, double p10, double p11)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5), static_cast<double>(p6), static_cast<double>(p7), static_cast<double>(p8), static_cast<double>(p9), static_cast<double>(p10), static_cast<double>(p11) };
    Invoke(13, nullptr, args, 12);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsDrawLine3D(double p0, double p1, double p2, double p3, double p4, double p5, double p6, double p7, double p8, double p9)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5), static_cast<double>(p6), static_cast<double>(p7), static_cast<double>(p8), static_cast<double>(p9) };
    Invoke(14, nullptr, args, 10);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsDrawLine(double p0, double p1, double p2, double p3, double p4, double p5, double p6, double p7)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5), static_cast<double>(p6), static_cast<double>(p7) };
    Invoke(15, nullptr, args, 8);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsDrawCircle(double p0, double p1, double p2, double p3, double p4, double p5, int p6)
{
    const double args[] = { static_cast<double>(p0), static_cast<double>(p1), static_cast<double>(p2), static_cast<double>(p3), static_cast<double>(p4), static_cast<double>(p5), static_cast<double>(p6) };
    Invoke(16, nullptr, args, 7);
}

extern "C" __declspec(dllexport) void WINAPI StlGraphicsClose()
{
    Invoke(17, nullptr, nullptr, 0);
}
