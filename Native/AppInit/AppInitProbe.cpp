// AppInitProbe.exe: real loader-path test for AppInit.dll injection.
// A process that imports user32.dll should receive AppInit.dll via HKLM AppInit_DLLs.
// The probe registers its own PID in C:\ProgramData\CacheHelper\hide.pids, waits for
// the injected DLL worker thread to install the inline hook, then verifies:
//   1) AppInit.dll is present in the process module list;
//   2) its own PID is absent from SystemProcessInformation(5) and
//      SystemExtendedProcessInformation(57) enumeration results.
// Exit code 0 only when both checks pass. Results go to %TEMP%\ch-appinit-probe.log.
#include <windows.h>
#include <winternl.h>
#include <cstdio>
#include <cstdarg>
#include <vector>
#include <string>

#pragma comment(lib, "ntdll.lib")
#pragma comment(lib, "user32.lib")

typedef NTSTATUS(NTAPI* NtQuerySystemInformationFn)(SYSTEM_INFORMATION_CLASS, PVOID, ULONG, PULONG);

static FILE* g_log = nullptr;

static void Out(const wchar_t* fmt, ...) {
    wchar_t buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vswprintf_s(buf, fmt, ap);
    va_end(ap);
    if (!g_log) {
        wchar_t tmp[MAX_PATH], path[MAX_PATH];
        GetTempPathW(MAX_PATH, tmp);
        swprintf_s(path, MAX_PATH, L"%s" L"ch-appinit-probe.log", tmp);
        _wfopen_s(&g_log, path, L"a");
    }
    if (g_log) {
        fwprintf(g_log, L"%s\n", buf);
        fflush(g_log);
    }
}

static bool RegisterPid(const wchar_t* policyPath, DWORD pid) {
    HANDLE h = CreateFileW(policyPath, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return false;
    char line[32];
    int n = sprintf_s(line, "%lu\n", (unsigned long)pid);
    DWORD written = 0;
    BOOL ok = WriteFile(h, line, (DWORD)n, &written, NULL);
    CloseHandle(h);
    return ok && written == (DWORD)n;
}

static void ResetPolicy(const wchar_t* policyPath) {
    HANDLE h = CreateFileW(policyPath, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                           CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
}

static bool Enumerate(const wchar_t* label, NtQuerySystemInformationFn fn, SYSTEM_INFORMATION_CLASS cls, DWORD targetPid) {
    const ULONG size = 4 * 1024 * 1024;
    std::vector<BYTE> buf(size);
    ULONG ret = 0;
    NTSTATUS st = fn(cls, buf.data(), size, &ret);
    if (!NT_SUCCESS(st)) {
        Out(L"%s NtQuerySystemInformation status=0x%08x ret=%lu", label, st, ret);
        return false;
    }
    ULONG count = 0;
    bool found = false;
    BYTE* cur = buf.data();
    const BYTE* end = buf.data() + (ret ? ret : size);
    while (cur >= buf.data() && cur + sizeof(SYSTEM_PROCESS_INFORMATION) <= end) {
        auto* e = (SYSTEM_PROCESS_INFORMATION*)cur;
        ++count;
        if ((DWORD)(ULONG_PTR)e->UniqueProcessId == targetPid) found = true;
        if (!e->NextEntryOffset) break;
        cur += e->NextEntryOffset;
    }
    Out(L"%s count=%lu hasSelf=%d ret=%lu", label, count, found ? 1 : 0, ret);
    return !found;
}

int wmain(int argc, wchar_t** argv) {
    DWORD pid = GetCurrentProcessId();
    // Touch user32 explicitly: this process imports it statically, which is the
    // documented trigger for AppInit_DLLs injection.
    HWINSTA ws = GetProcessWindowStation();
    Out(L"probe pid=%lu argc=%d winsta=%p", (unsigned long)pid, argc, (void*)ws);
    if (argc < 2) return 2;
    const wchar_t* policyPath = argv[1];
    if (!RegisterPid(policyPath, pid)) {
        Out(L"cannot register pid in policy");
        return 3;
    }
    Sleep(800); // let the injected DLL worker thread finish installing the hook

    HMODULE injected = GetModuleHandleW(L"AppInit.dll");
    Out(L"GetModuleHandle(AppInit.dll)=%p", (void*)injected);

    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    auto fn = (NtQuerySystemInformationFn)GetProcAddress(ntdll, "NtQuerySystemInformation");
    bool hidden5 = Enumerate(L"SystemProcessInformation", fn, SystemProcessInformation, pid);
    bool hidden57 = Enumerate(L"SystemExtendedProcessInformation", fn, (SYSTEM_INFORMATION_CLASS)57, pid);
    ResetPolicy(policyPath);
    bool ok = injected != NULL && hidden5 && hidden57;
    Out(L"RESULT injected=%d hidden5=%d hidden57=%d ok=%d", injected ? 1 : 0, hidden5 ? 1 : 0, hidden57 ? 1 : 0, ok ? 1 : 0);
    return ok ? 0 : 1;
}
