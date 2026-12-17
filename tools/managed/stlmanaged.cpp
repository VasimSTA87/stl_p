// Windows x64 bridge to .NET Framework 4.x. No /clr compilation is needed.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <metahost.h>
#include <mscoree.h>
#include <cstring>
#pragma comment(lib, "mscoree.lib")

// The caller supplies a writable four-byte result buffer. The STL compiler
// and interpreter enforce its minimum size before entering this export.
// The return value is HRESULT; a negative managed result is NOT an error.
extern "C" __declspec(dllexport) HRESULT WINAPI StlManagedInvoke(
    LPCWSTR assemblyPath, LPCWSTR typeName, LPCWSTR methodName,
    LPCWSTR argument, unsigned char* result) noexcept
{
    if (!result) return E_POINTER;
    std::memset(result, 0, sizeof(DWORD));
    if (!assemblyPath || !*assemblyPath || !typeName || !*typeName ||
        !methodName || !*methodName || !argument) return E_INVALIDARG;

    wchar_t fullPath[32768];
    DWORD pathLength = GetFullPathNameW(assemblyPath, ARRAYSIZE(fullPath), fullPath, nullptr);
    if (!pathLength) return HRESULT_FROM_WIN32(GetLastError());
    if (pathLength >= ARRAYSIZE(fullPath)) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);

    DWORD attributes = GetFileAttributesW(fullPath);
    if (attributes == INVALID_FILE_ATTRIBUTES) return HRESULT_FROM_WIN32(GetLastError());
    if (attributes & FILE_ATTRIBUTE_DIRECTORY) return HRESULT_FROM_WIN32(ERROR_DIRECTORY);

    ICLRMetaHost* meta = nullptr;
    ICLRRuntimeInfo* runtime = nullptr;
    ICLRRuntimeHost* host = nullptr;
    BOOL loadable = FALSE, started = FALSE;
    DWORD startupFlags = 0, value = 0;

    HRESULT hr = CLRCreateInstance(CLSID_CLRMetaHost, IID_ICLRMetaHost,
        reinterpret_cast<void**>(&meta));
    if (SUCCEEDED(hr)) hr = meta->GetRuntime(L"v4.0.30319", IID_ICLRRuntimeInfo,
        reinterpret_cast<void**>(&runtime));
    if (SUCCEEDED(hr)) hr = runtime->IsLoadable(&loadable);
    if (SUCCEEDED(hr) && !loadable) hr = E_FAIL;
    if (SUCCEEDED(hr)) hr = runtime->GetInterface(CLSID_CLRRuntimeHost, IID_ICLRRuntimeHost,
        reinterpret_cast<void**>(&host));
    if (SUCCEEDED(hr)) hr = runtime->IsStarted(&started, &startupFlags);
    if (SUCCEEDED(hr) && !started) hr = host->Start();
    if (SUCCEEDED(hr)) hr = host->ExecuteInDefaultAppDomain(fullPath, typeName,
        methodName, argument, &value);
    if (hr == S_OK) std::memcpy(result, &value, sizeof(value));

    // Do not stop CLR: it is shared by subsequent calls and, in the editor,
    // by the interpreter itself. No CLR work takes place inside DllMain.
    if (host) host->Release();
    if (runtime) runtime->Release();
    if (meta) meta->Release();
    return hr;
}
