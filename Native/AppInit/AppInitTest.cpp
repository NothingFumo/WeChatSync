// AppInit 自测：加载 AppInit.dll 前后各枚举一次进程列表，确认 hide.pids 中的 PID 被过滤。
// 用法：AppInitTest.exe <AppInit.dll 路径> <要隐藏的 PID> [日志文件]
#include <windows.h>
#include <winternl.h>
#include <cstdio>
#include <cstdlib>
#include <cstdarg>
#include <vector>

#pragma comment(lib, "ntdll.lib")

typedef NTSTATUS(NTAPI* NtQuerySystemInformationFn)(SYSTEM_INFORMATION_CLASS, PVOID, ULONG, PULONG);

static FILE* g_log = nullptr;
static void Out(const wchar_t* fmt, ...) {
    wchar_t buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vswprintf_s(buf, fmt, ap);
    va_end(ap);
    if (!g_log) {
        wchar_t tmp[MAX_PATH];
        GetTempPathW(MAX_PATH, tmp);
        wchar_t path[MAX_PATH];
        swprintf_s(path, L"%s" L"ch-appinit-test.log", tmp);
        _wfopen_s(&g_log, path, L"a");
    }
    if (g_log) { fwprintf(g_log, L"%s\n", buf); fflush(g_log); }
}

static bool EnumerateHasPid(NtQuerySystemInformationFn fn, DWORD targetPid, ULONG* outCount) {
    const ULONG size = 2 * 1024 * 1024;
    std::vector<BYTE> buf(size);
    ULONG ret = 0;
    NTSTATUS st = fn(SystemProcessInformation, buf.data(), size, &ret);
    if (!NT_SUCCESS(st)) { Out(L"NtQuerySystemInformation status=0x%08x ret=%lu", st, ret); return false; }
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
    if (outCount) *outCount = count;
    return found;
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 3) { Out(L"usage: AppInitTest <dll> <pid>"); return 2; }
    DWORD pid = (DWORD)_wtoi(argv[2]);
    Out(L"argc=%d dll=%s pid=%lu", argc, argv[1], pid);
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    auto fn = (NtQuerySystemInformationFn)GetProcAddress(ntdll, "NtQuerySystemInformation");
    Out(L"fn=%p", (void*)fn);
    ULONG beforeCount = 0;
    bool before = EnumerateHasPid(fn, pid, &beforeCount);
    Out(L"before has=%d count=%lu", before ? 1 : 0, beforeCount);

    HMODULE h = LoadLibraryW(argv[1]);
    Out(L"LoadLibrary=%p err=%lu", (void*)h, GetLastError());
    if (!h) return 3;
    Sleep(300); // 等 DLL 工作线程在加载器锁外完成 hook 安装

    fn = (NtQuerySystemInformationFn)GetProcAddress(ntdll, "NtQuerySystemInformation");
    ULONG afterCount = 0;
    bool after = EnumerateHasPid(fn, pid, &afterCount);
    Out(L"after has=%d count=%lu", after ? 1 : 0, afterCount);
    return (before && !after) ? 0 : 1;
}
