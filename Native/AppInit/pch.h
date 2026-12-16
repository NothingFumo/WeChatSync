#pragma once
// AppInit.dll：被 AppInit_DLLs 加载进每个加载 user32.dll 的新桌面进程。
// 仅安装对 ntdll!NtQuerySystemInformation 的用户态 inline hook，
// 过滤 SystemProcessInformation(5) / SystemExtendedProcessInformation(57) 中
// 位于 C:\ProgramData\CacheHelper\hide.pids 的 PID。不改内核、不 Hook 其他 API。
#include <windows.h>
#include <winternl.h>
#include <string>
#include <vector>
#include <cstdio>
#include <mutex>

#pragma comment(lib, "user32.lib")
