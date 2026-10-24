#include <windows.h>
#include <comdef.h>
#include <taskschd.h>
#include <stdio.h>
#include <string.h>
#include <vector>
#include <string>
#include <tlhelp32.h>

#pragma comment(lib, "taskschd.lib")
#pragma comment(lib, "comsupp.lib")

#ifndef NT_SUCCESS
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)
#endif

// Define UNICODE_STRING for NtQueryInformationProcess usage
typedef struct _UNICODE_STRING {
    USHORT Length;
    USHORT MaximumLength;
    PWSTR  Buffer;
} UNICODE_STRING, *PUNICODE_STRING;

extern "C" __declspec(dllexport) BOOL __cdecl InitializePlugin();
extern "C" __declspec(dllexport) void __cdecl ShutdownPlugin();
extern "C" __declspec(dllexport) int __cdecl CheckScheduledShutdowns(char* outBuffer, int bufferSize);
extern "C" __declspec(dllexport) int __cdecl CancelAllShutdowns(char* outLog, int logSize);
extern "C" __declspec(dllexport) BOOL __cdecl IsShutdownTimerActive();
extern "C" __declspec(dllexport) int __cdecl GetShutdownTimerSeconds();

static BOOL g_initialized = FALSE;

struct ShutdownTaskInfo {
    wchar_t taskName[256];
    wchar_t taskPath[512];
    wchar_t fullPath[512];
    wchar_t nextRunTime[64];
    int secondsRemaining;
    int sourceType;
};

BOOL InitializePlugin()
{
    if (g_initialized) return TRUE;
    HRESULT hr = CoInitializeEx(NULL, COINIT_APARTMENTTHREADED);
    if (FAILED(hr) && hr != RPC_E_CHANGED_MODE) return FALSE;
    g_initialized = TRUE;
    return TRUE;
}

void ShutdownPlugin()
{
    if (g_initialized) {
        CoUninitialize();
        g_initialized = FALSE;
    }
}

// Get command line of a process by PID using NtQueryInformationProcess
static std::wstring GetProcessCommandLine(DWORD pid)
{
    std::wstring result;

    typedef NTSTATUS (WINAPI *pNtQueryInformationProcess)(HANDLE, ULONG, PVOID, ULONG, PULONG);
    HMODULE hNtdll = GetModuleHandleW(L"ntdll.dll");
    if (!hNtdll) return result;

    pNtQueryInformationProcess NtQueryInformationProcess = 
        (pNtQueryInformationProcess)GetProcAddress(hNtdll, "NtQueryInformationProcess");
    if (!NtQueryInformationProcess) return result;

    HANDLE hProcess = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, FALSE, pid);
    if (!hProcess) return result;

    struct {
        PVOID Reserved1;
        PVOID PebBaseAddress;
        PVOID Reserved2[2];
        ULONG_PTR UniqueProcessId;
        PVOID Reserved3;
    } pbi = {0};

    ULONG retLen = 0;
    NTSTATUS status = NtQueryInformationProcess(hProcess, 0, &pbi, sizeof(pbi), &retLen);
    if (!NT_SUCCESS(status)) { CloseHandle(hProcess); return result; }

#ifdef _WIN64
    const ULONG_PTR cmdLineOffset = 0x70;
#else
    const ULONG_PTR cmdLineOffset = 0x40;
#endif

    PVOID ppParams = NULL;
    SIZE_T read = 0;
    if (!ReadProcessMemory(hProcess, (BYTE*)pbi.PebBaseAddress + 0x20, &ppParams, sizeof(ppParams), &read)) {
        CloseHandle(hProcess);
        return result;
    }

    UNICODE_STRING cmdLine;
    if (!ReadProcessMemory(hProcess, (BYTE*)ppParams + cmdLineOffset, &cmdLine, sizeof(cmdLine), &read)) {
        CloseHandle(hProcess);
        return result;
    }

    if (cmdLine.Buffer && cmdLine.Length > 0) {
        wchar_t* buf = new wchar_t[cmdLine.Length / sizeof(wchar_t) + 1];
        if (ReadProcessMemory(hProcess, cmdLine.Buffer, buf, cmdLine.Length, &read)) {
            buf[cmdLine.Length / sizeof(wchar_t)] = L'\0';
            result = buf;
        }
        delete[] buf;
    }

    CloseHandle(hProcess);
    return result;
}

// Parse /t or /time argument from shutdown.exe command line
static int ParseShutdownTimer(const std::wstring& cmdLine)
{
    std::wstring lower = cmdLine;
    for (size_t i = 0; i < lower.length(); i++) lower[i] = towlower(lower[i]);

    const wchar_t* patterns[] = { L"/t ", L"/t:", L"-t ", L"-t:", L"/time ", L"/time:", L"-time ", L"-time:" };
    for (const wchar_t* pat : patterns) {
        size_t pos = lower.find(pat);
        if (pos != std::wstring::npos) {
            size_t start = pos + wcslen(pat);
            while (start < lower.length() && iswspace(lower[start])) start++;
            int seconds = 0;
            if (swscanf_s(lower.c_str() + start, L"%d", &seconds) == 1) {
                return seconds;
            }
        }
    }
    return 30;
}

BOOL IsShutdownTimerActive()
{
    HANDLE hSnapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (hSnapshot == INVALID_HANDLE_VALUE) return FALSE;

    PROCESSENTRY32W pe;
    pe.dwSize = sizeof(pe);
    BOOL found = FALSE;

    if (Process32FirstW(hSnapshot, &pe)) {
        do {
            if (_wcsicmp(pe.szExeFile, L"shutdown.exe") == 0) {
                found = TRUE;
                break;
            }
        } while (Process32NextW(hSnapshot, &pe));
    }
    CloseHandle(hSnapshot);
    return found;
}

int GetShutdownTimerSeconds()
{
    HANDLE hSnapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (hSnapshot == INVALID_HANDLE_VALUE) return -1;

    PROCESSENTRY32W pe;
    pe.dwSize = sizeof(pe);
    int bestSeconds = -1;

    if (Process32FirstW(hSnapshot, &pe)) {
        do {
            if (_wcsicmp(pe.szExeFile, L"shutdown.exe") == 0) {
                std::wstring cmdLine = GetProcessCommandLine(pe.th32ProcessID);
                if (!cmdLine.empty()) {
                    int seconds = ParseShutdownTimer(cmdLine);
                    if (seconds > bestSeconds) bestSeconds = seconds;
                }
            }
        } while (Process32NextW(hSnapshot, &pe));
    }
    CloseHandle(hSnapshot);

    if (bestSeconds < 0) {
        typedef NTSTATUS (WINAPI *pNtQuerySystemInformation)(ULONG, PVOID, ULONG, PULONG);
        HMODULE hNtdll = GetModuleHandleW(L"ntdll.dll");
        if (hNtdll) {
            pNtQuerySystemInformation NtQuerySystemInformation = 
                (pNtQuerySystemInformation)GetProcAddress(hNtdll, "NtQuerySystemInformation");
            if (NtQuerySystemInformation) {
                struct {
                    ULONG ShutdownInProgress;
                    ULONG ShutdownTime;
                } shutdownInfo = {0};

                ULONG returnLength = 0;
                NTSTATUS status = NtQuerySystemInformation(0x25, &shutdownInfo, sizeof(shutdownInfo), &returnLength);

                if (NT_SUCCESS(status) && shutdownInfo.ShutdownInProgress) {
                    DWORD now = GetTickCount();
                    if (shutdownInfo.ShutdownTime > now) {
                        bestSeconds = (int)((shutdownInfo.ShutdownTime - now) / 1000);
                    } else {
                        bestSeconds = 0;
                    }
                }
            }
        }
    }

    return bestSeconds;
}

std::string JsonEscape(const char* str)
{
    std::string result;
    for (const char* p = str; *p; p++) {
        switch (*p) {
            case '"': result += "\\\""; break;
            case '\\': result += "\\\\"; break;
            case '\b': result += "\\b"; break;
            case '\f': result += "\\f"; break;
            case '\n': result += "\n"; break;
            case '\r': result += "\\r"; break;
            case '\t': result += "\\t"; break;
            default:
                if ((unsigned char)*p < 0x20) {
                    char buf[8];
                    sprintf_s(buf, "\\u%04x", (unsigned char)*p);
                    result += buf;
                } else {
                    result += *p;
                }
        }
    }
    return result;
}

std::wstring GetFullTaskPath(const std::wstring& folderPath, const std::wstring& taskName)
{
    std::wstring result = folderPath;
    if (result.empty() || result == L"\\") {
        result = L"\\" + taskName;
    } else if (result[result.length() - 1] == L'\\') {
        result += taskName;
    } else {
        result += L"\\" + taskName;
    }
    return result;
}

void ToLowerW(std::wstring& s)
{
    for (size_t i = 0; i < s.length(); i++) {
        s[i] = towlower(s[i]);
    }
}

int CheckTaskScheduler(std::vector<ShutdownTaskInfo>& tasks)
{
    HRESULT hr = S_OK;
    int foundCount = 0;

    ITaskService* pService = NULL;
    hr = CoCreateInstance(CLSID_TaskScheduler, NULL, CLSCTX_INPROC_SERVER, IID_ITaskService, (void**)&pService);
    if (FAILED(hr)) return 0;

    hr = pService->Connect(_variant_t(), _variant_t(), _variant_t(), _variant_t());
    if (FAILED(hr)) { pService->Release(); return 0; }

    ITaskFolder* pRootFolder = NULL;
    hr = pService->GetFolder(_bstr_t(L"\\"), &pRootFolder);
    pService->Release();
    if (FAILED(hr)) return 0;

    std::vector<ITaskFolder*> folders;
    folders.push_back(pRootFolder);

    for (size_t f = 0; f < folders.size(); f++) {
        ITaskFolder* pFolder = folders[f];

        BSTR folderPathBstr = NULL;
        pFolder->get_Path(&folderPathBstr);
        std::wstring folderPath(folderPathBstr ? folderPathBstr : L"\\");
        SysFreeString(folderPathBstr);

        IRegisteredTaskCollection* pTasks = NULL;
        hr = pFolder->GetTasks(TASK_ENUM_HIDDEN, &pTasks);
        if (FAILED(hr)) continue;

        LONG count = 0;
        pTasks->get_Count(&count);

        for (LONG i = 1; i <= count; i++) {
            IRegisteredTask* pTask = NULL;
            hr = pTasks->get_Item(_variant_t(i), &pTask);
            if (FAILED(hr)) continue;

            BSTR taskName = NULL;
            pTask->get_Name(&taskName);
            BSTR taskPath = NULL;
            pTask->get_Path(&taskPath);

            std::wstring name(taskName ? taskName : L"");
            std::wstring path(taskPath ? taskPath : L"");

            bool isShutdownTask = false;
            std::wstring lowerName = name;
            std::wstring lowerPath = path;
            ToLowerW(lowerName);
            ToLowerW(lowerPath);

            if (lowerName.find(L"shutdown") != std::wstring::npos ||
                lowerName.find(L"выключ") != std::wstring::npos ||
                lowerName.find(L"отключ") != std::wstring::npos ||
                lowerName.find(L"poweroff") != std::wstring::npos ||
                lowerName.find(L"reboot") != std::wstring::npos ||
                lowerName.find(L"restart") != std::wstring::npos ||
                lowerName.find(L"перезагруз") != std::wstring::npos ||
                lowerPath.find(L"shutdown") != std::wstring::npos ||
                lowerPath.find(L"выключ") != std::wstring::npos) {
                isShutdownTask = true;
            }

            // Skip system maintenance tasks in Microsoft\Windows folders
            // These are not user-scheduled shutdowns
            if (isShutdownTask && lowerPath.find(L"\\microsoft\\windows\\") != std::wstring::npos) {
                isShutdownTask = false;
            }

            if (!isShutdownTask) {
                ITaskDefinition* pDef = NULL;
                hr = pTask->get_Definition(&pDef);
                if (SUCCEEDED(hr) && pDef) {
                    IActionCollection* pActions = NULL;
                    hr = pDef->get_Actions(&pActions);
                    if (SUCCEEDED(hr) && pActions) {
                        LONG actionCount = 0;
                        pActions->get_Count(&actionCount);
                        for (LONG a = 1; a <= actionCount; a++) {
                            IAction* pAction = NULL;
                            hr = pActions->get_Item(a, &pAction);
                            if (SUCCEEDED(hr) && pAction) {
                                TASK_ACTION_TYPE actionType;
                                hr = pAction->get_Type(&actionType);
                                if (SUCCEEDED(hr) && actionType == TASK_ACTION_EXEC) {
                                    IExecAction* pExec = NULL;
                                    hr = pAction->QueryInterface(IID_IExecAction, (void**)&pExec);
                                    if (SUCCEEDED(hr) && pExec) {
                                        BSTR pathBstr = NULL;
                                        pExec->get_Path(&pathBstr);
                                        BSTR argsBstr = NULL;
                                        pExec->get_Arguments(&argsBstr);

                                        std::wstring execPath(pathBstr ? pathBstr : L"");
                                        std::wstring execArgs(argsBstr ? argsBstr : L"");
                                        std::wstring lowerExec = execPath + L" " + execArgs;
                                        ToLowerW(lowerExec);

                                        if (lowerExec.find(L"shutdown") != std::wstring::npos ||
                                            lowerExec.find(L"poweroff") != std::wstring::npos ||
                                            lowerExec.find(L"выключ") != std::wstring::npos ||
                                            lowerExec.find(L"initiate") != std::wstring::npos) {
                                            isShutdownTask = true;
                                        }

                                        SysFreeString(pathBstr);
                                        SysFreeString(argsBstr);
                                        pExec->Release();
                                    }
                                }
                                pAction->Release();
                            }
                        }
                        pActions->Release();
                    }
                    pDef->Release();
                }
            }

            if (isShutdownTask) {
                ShutdownTaskInfo info = {};
                wcsncpy_s(info.taskName, 256, name.c_str(), _TRUNCATE);
                wcsncpy_s(info.taskPath, 512, path.c_str(), _TRUNCATE);

                std::wstring fullPath = GetFullTaskPath(folderPath, name);
                wcsncpy_s(info.fullPath, 512, fullPath.c_str(), _TRUNCATE);

                info.sourceType = 1;

                DATE nextRunDate = 0;
                hr = pTask->get_NextRunTime(&nextRunDate);
                if (SUCCEEDED(hr) && nextRunDate > 0) {
                    SYSTEMTIME st;
                    VariantTimeToSystemTime(nextRunDate, &st);
                    swprintf_s(info.nextRunTime, 64, L"%04d-%02d-%02d %02d:%02d:%02d",
                               st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);

                    FILETIME ft;
                    SystemTimeToFileTime(&st, &ft);
                    ULARGE_INTEGER taskTime;
                    taskTime.LowPart = ft.dwLowDateTime;
                    taskTime.HighPart = ft.dwHighDateTime;

                    FILETIME nowFt;
                    GetSystemTimeAsFileTime(&nowFt);
                    ULARGE_INTEGER nowTime;
                    nowTime.LowPart = nowFt.dwLowDateTime;
                    nowTime.HighPart = nowFt.dwHighDateTime;

                    LONGLONG diff = (taskTime.QuadPart - nowTime.QuadPart) / 10000000LL;
                    info.secondsRemaining = (int)diff;
                }

                tasks.push_back(info);
                foundCount++;
            }

            SysFreeString(taskName);
            SysFreeString(taskPath);
            pTask->Release();
        }

        pTasks->Release();

        ITaskFolderCollection* pSubFolders = NULL;
        hr = pFolder->GetFolders(0, &pSubFolders);
        if (SUCCEEDED(hr) && pSubFolders) {
            LONG subCount = 0;
            pSubFolders->get_Count(&subCount);
            for (LONG s = 1; s <= subCount; s++) {
                ITaskFolder* pSub = NULL;
                hr = pSubFolders->get_Item(_variant_t(s), &pSub);
                if (SUCCEEDED(hr) && pSub) folders.push_back(pSub);
            }
            pSubFolders->Release();
        }
    }

    for (auto* folder : folders) folder->Release();
    return foundCount;
}

int CheckShutdownProcesses(std::vector<ShutdownTaskInfo>& tasks)
{
    int foundCount = 0;

    HANDLE hSnapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (hSnapshot == INVALID_HANDLE_VALUE) return 0;

    PROCESSENTRY32W pe;
    pe.dwSize = sizeof(pe);

    if (Process32FirstW(hSnapshot, &pe)) {
        do {
            if (_wcsicmp(pe.szExeFile, L"shutdown.exe") == 0) {
                std::wstring cmdLine = GetProcessCommandLine(pe.th32ProcessID);
                int seconds = ParseShutdownTimer(cmdLine);

                ShutdownTaskInfo info = {};
                wcscpy_s(info.taskName, L"Active Shutdown Process (shutdown.exe)");
                wcscpy_s(info.taskPath, L"Process");
                wcscpy_s(info.fullPath, L"Process");
                info.sourceType = 2;
                info.secondsRemaining = seconds;

                SYSTEMTIME st;
                GetSystemTime(&st);
                FILETIME ft;
                SystemTimeToFileTime(&st, &ft);
                ULARGE_INTEGER ull;
                ull.LowPart = ft.dwLowDateTime;
                ull.HighPart = ft.dwHighDateTime;
                ull.QuadPart += (LONGLONG)seconds * 10000000LL;
                ft.dwLowDateTime = ull.LowPart;
                ft.dwHighDateTime = ull.HighPart;
                FileTimeToSystemTime(&ft, &st);
                swprintf_s(info.nextRunTime, 64, L"%04d-%02d-%02d %02d:%02d:%02d",
                           st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);

                tasks.push_back(info);
                foundCount++;
            }
        } while (Process32NextW(hSnapshot, &pe));
    }
    CloseHandle(hSnapshot);

    return foundCount;
}

int CheckScheduledShutdowns(char* outBuffer, int bufferSize)
{
    if (!g_initialized) InitializePlugin();
    if (!outBuffer || bufferSize <= 0) return -1;

    outBuffer[0] = '\0';
    std::vector<ShutdownTaskInfo> tasks;

    CheckShutdownProcesses(tasks);

    int shutdownSeconds = GetShutdownTimerSeconds();
    if (shutdownSeconds >= 0) {
        bool alreadyAdded = false;
        for (size_t idx = 0; idx < tasks.size(); idx++) {
            if (tasks[idx].sourceType == 2) {
                alreadyAdded = true;
                tasks[idx].secondsRemaining = shutdownSeconds;

                SYSTEMTIME st;
                GetSystemTime(&st);
                FILETIME ft;
                SystemTimeToFileTime(&st, &ft);
                ULARGE_INTEGER ull;
                ull.LowPart = ft.dwLowDateTime;
                ull.HighPart = ft.dwHighDateTime;
                ull.QuadPart += (LONGLONG)shutdownSeconds * 10000000LL;
                ft.dwLowDateTime = ull.LowPart;
                ft.dwHighDateTime = ull.HighPart;
                FileTimeToSystemTime(&ft, &st);
                swprintf_s(tasks[idx].nextRunTime, 64, L"%04d-%02d-%02d %02d:%02d:%02d",
                           st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
                break;
            }
        }

        if (!alreadyAdded) {
            ShutdownTaskInfo info = {};
            wcscpy_s(info.taskName, L"Active Shutdown Timer (shutdown /t)");
            wcscpy_s(info.taskPath, L"System");
            wcscpy_s(info.fullPath, L"System");
            info.sourceType = 2;
            info.secondsRemaining = shutdownSeconds;

            SYSTEMTIME st;
            GetSystemTime(&st);
            FILETIME ft;
            SystemTimeToFileTime(&st, &ft);
            ULARGE_INTEGER ull;
            ull.LowPart = ft.dwLowDateTime;
            ull.HighPart = ft.dwHighDateTime;
            ull.QuadPart += (LONGLONG)shutdownSeconds * 10000000LL;
            ft.dwLowDateTime = ull.LowPart;
            ft.dwHighDateTime = ull.HighPart;
            FileTimeToSystemTime(&ft, &st);
            swprintf_s(info.nextRunTime, 64, L"%04d-%02d-%02d %02d:%02d:%02d",
                       st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);

            tasks.push_back(info);
        }
    }

    CheckTaskScheduler(tasks);

    std::string json = "{";
    json += "\"count\":" + std::to_string((int)tasks.size()) + ",";
    json += "\"tasks\":[";

    for (size_t i = 0; i < tasks.size(); i++) {
        if (i > 0) json += ",";

        char nameUtf8[512];
        char pathUtf8[1024];
        char fullPathUtf8[1024];
        char timeUtf8[128];

        WideCharToMultiByte(CP_UTF8, 0, tasks[i].taskName, -1, nameUtf8, 512, NULL, NULL);
        WideCharToMultiByte(CP_UTF8, 0, tasks[i].taskPath, -1, pathUtf8, 1024, NULL, NULL);
        WideCharToMultiByte(CP_UTF8, 0, tasks[i].fullPath, -1, fullPathUtf8, 1024, NULL, NULL);
        WideCharToMultiByte(CP_UTF8, 0, tasks[i].nextRunTime, -1, timeUtf8, 128, NULL, NULL);

        json += "{";
        json += "\"name\":\"" + JsonEscape(nameUtf8) + "\",";
        json += "\"path\":\"" + JsonEscape(pathUtf8) + "\",";
        json += "\"fullPath\":\"" + JsonEscape(fullPathUtf8) + "\",";
        json += "\"nextRun\":\"" + JsonEscape(timeUtf8) + "\",";
        json += "\"secondsRemaining\":" + std::to_string(tasks[i].secondsRemaining) + ",";
        json += "\"source\":" + std::to_string(tasks[i].sourceType);
        json += "}";
    }

    json += "]}";

    int len = (int)json.length();
    if (len >= bufferSize) len = bufferSize - 1;
    memcpy(outBuffer, json.c_str(), len);
    outBuffer[len] = '\0';

    return (int)tasks.size();
}

int CancelAllShutdowns(char* outLog, int logSize)
{
    if (!g_initialized) InitializePlugin();
    if (!outLog || logSize <= 0) return -1;

    outLog[0] = '\0';
    std::string log;
    int cancelledCount = 0;

    {
        STARTUPINFOW si = { sizeof(si) };
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = SW_HIDE;
        PROCESS_INFORMATION pi = {};

        wchar_t cmd[] = L"cmd /c shutdown /a";
        if (CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi)) {
            WaitForSingleObject(pi.hProcess, 5000);
            DWORD exitCode = 0;
            GetExitCodeProcess(pi.hProcess, &exitCode);
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            if (exitCode == 0) {
                log += "[OK] shutdown /a: Таймер отменен\n";
                cancelledCount++;
            } else if (exitCode == 1190) {
                log += "[INFO] shutdown /a: Нет активного таймера (код 1190)\n";
            } else {
                log += "[WARN] shutdown /a: Код выхода " + std::to_string(exitCode) + "\n";
            }
        } else {
            log += "[FAIL] Не удалось запустить shutdown /a\n";
        }
    }

    {
        HMODULE hAdvapi = LoadLibraryW(L"advapi32.dll");
        if (hAdvapi) {
            typedef BOOL (WINAPI *pAbortSystemShutdown)(LPWSTR);
            pAbortSystemShutdown AbortSystemShutdown = (pAbortSystemShutdown)GetProcAddress(hAdvapi, "AbortSystemShutdownW");
            if (AbortSystemShutdown) {
                if (AbortSystemShutdown(NULL)) {
                    log += "[OK] AbortSystemShutdown(NULL): Активный таймер отменен\n";
                    cancelledCount++;
                } else {
                    DWORD err = GetLastError();
                    if (err == ERROR_NO_SHUTDOWN_IN_PROGRESS) {
                        log += "[INFO] AbortSystemShutdown: Нет активного таймера\n";
                    } else if (err == ERROR_ACCESS_DENIED) {
                        log += "[INFO] AbortSystemShutdown: Нет активного таймера (доступ запрещен)\n";
                    } else {
                        log += "[WARN] AbortSystemShutdown failed: " + std::to_string(err) + "\n";
                    }
                }

                wchar_t localName[MAX_COMPUTERNAME_LENGTH + 1] = {0};
                DWORD nameSize = MAX_COMPUTERNAME_LENGTH + 1;
                if (GetComputerNameW(localName, &nameSize)) {
                    if (AbortSystemShutdown(localName)) {
                        log += "[OK] AbortSystemShutdown(local): Активный таймер отменен\n";
                        cancelledCount++;
                    }
                }
            }
            FreeLibrary(hAdvapi);
        }
    }

    {
        HANDLE hSnapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (hSnapshot != INVALID_HANDLE_VALUE) {
            PROCESSENTRY32W pe;
            pe.dwSize = sizeof(pe);
            int killed = 0;
            if (Process32FirstW(hSnapshot, &pe)) {
                do {
                    if (_wcsicmp(pe.szExeFile, L"shutdown.exe") == 0) {
                        HANDLE hProcess = OpenProcess(PROCESS_TERMINATE, FALSE, pe.th32ProcessID);
                        if (hProcess) {
                            if (TerminateProcess(hProcess, 0)) {
                                killed++;
                            }
                            CloseHandle(hProcess);
                        }
                    }
                } while (Process32NextW(hSnapshot, &pe));
            }
            CloseHandle(hSnapshot);
            if (killed > 0) {
                log += "[OK] Завершено " + std::to_string(killed) + " процесс(ов) shutdown.exe\n";
                cancelledCount += killed;
            }
        }
    }

    HRESULT hr = S_OK;
    ITaskService* pService = NULL;
    hr = CoCreateInstance(CLSID_TaskScheduler, NULL, CLSCTX_INPROC_SERVER, IID_ITaskService, (void**)&pService);
    if (SUCCEEDED(hr)) {
        hr = pService->Connect(_variant_t(), _variant_t(), _variant_t(), _variant_t());
        if (SUCCEEDED(hr)) {
            ITaskFolder* pRootFolder = NULL;
            hr = pService->GetFolder(_bstr_t(L"\\"), &pRootFolder);
            if (SUCCEEDED(hr)) {
                std::vector<std::pair<std::wstring, ITaskFolder*>> toDelete;
                std::vector<ITaskFolder*> folders;
                folders.push_back(pRootFolder);

                for (size_t f = 0; f < folders.size(); f++) {
                    ITaskFolder* pFolder = folders[f];

                    BSTR folderPathBstr = NULL;
                    pFolder->get_Path(&folderPathBstr);
                    std::wstring folderPath(folderPathBstr ? folderPathBstr : L"\\");
                    SysFreeString(folderPathBstr);

                    IRegisteredTaskCollection* pTasks = NULL;
                    hr = pFolder->GetTasks(TASK_ENUM_HIDDEN, &pTasks);
                    if (SUCCEEDED(hr) && pTasks) {
                        LONG count = 0;
                        pTasks->get_Count(&count);

                        for (LONG i = 1; i <= count; i++) {
                            IRegisteredTask* pTask = NULL;
                            hr = pTasks->get_Item(_variant_t(i), &pTask);
                            if (FAILED(hr) || !pTask) continue;

                            BSTR taskName = NULL;
                            pTask->get_Name(&taskName);
                            std::wstring name(taskName ? taskName : L"");
                            SysFreeString(taskName);

                            bool isShutdown = false;
                            std::wstring lower = name;
                            ToLowerW(lower);
                            if (lower.find(L"shutdown") != std::wstring::npos ||
                                lower.find(L"выключ") != std::wstring::npos ||
                                lower.find(L"отключ") != std::wstring::npos ||
                                lower.find(L"poweroff") != std::wstring::npos ||
                                lower.find(L"reboot") != std::wstring::npos ||
                                lower.find(L"restart") != std::wstring::npos ||
                                lower.find(L"перезагруз") != std::wstring::npos) {
                                isShutdown = true;
                            }

                            std::wstring lowerFolder = folderPath;
                            ToLowerW(lowerFolder);
                            if (isShutdown && lowerFolder.find(L"\\microsoft\\windows\\") != std::wstring::npos) {
                                isShutdown = false;
                            }

                            if (!isShutdown) {
                                ITaskDefinition* pDef = NULL;
                                hr = pTask->get_Definition(&pDef);
                                if (SUCCEEDED(hr) && pDef) {
                                    IActionCollection* pActions = NULL;
                                    hr = pDef->get_Actions(&pActions);
                                    if (SUCCEEDED(hr) && pActions) {
                                        LONG ac = 0;
                                        pActions->get_Count(&ac);
                                        for (LONG a = 1; a <= ac; a++) {
                                            IAction* pAct = NULL;
                                            hr = pActions->get_Item(a, &pAct);
                                            if (SUCCEEDED(hr) && pAct) {
                                                TASK_ACTION_TYPE atype;
                                                hr = pAct->get_Type(&atype);
                                                if (SUCCEEDED(hr) && atype == TASK_ACTION_EXEC) {
                                                    IExecAction* pExec = NULL;
                                                    hr = pAct->QueryInterface(IID_IExecAction, (void**)&pExec);
                                                    if (SUCCEEDED(hr) && pExec) {
                                                        BSTR pathB = NULL, argsB = NULL;
                                                        pExec->get_Path(&pathB);
                                                        pExec->get_Arguments(&argsB);
                                                        std::wstring full(pathB ? pathB : L"");
                                                        full += L" ";
                                                        full += argsB ? argsB : L"";
                                                        std::wstring lf = full;
                                                        ToLowerW(lf);
                                                        if (lf.find(L"shutdown") != std::wstring::npos ||
                                                            lf.find(L"poweroff") != std::wstring::npos ||
                                                            lf.find(L"выключ") != std::wstring::npos) isShutdown = true;
                                                        if (isShutdown && lowerFolder.find(L"\\microsoft\\windows\\") != std::wstring::npos) {
                                                            isShutdown = false;
                                                        }
                                                        SysFreeString(pathB);
                                                        SysFreeString(argsB);
                                                        pExec->Release();
                                                    }
                                                }
                                                pAct->Release();
                                            }
                                        }
                                        pActions->Release();
                                    }
                                    pDef->Release();
                                }
                            }

                            if (isShutdown) {
                                std::wstring fullPath = GetFullTaskPath(folderPath, name);
                                toDelete.push_back({fullPath, pFolder});
                            }

                            pTask->Release();
                        }
                        pTasks->Release();
                    }

                    ITaskFolderCollection* pSubs = NULL;
                    hr = pFolder->GetFolders(0, &pSubs);
                    if (SUCCEEDED(hr) && pSubs) {
                        LONG sc = 0;
                        pSubs->get_Count(&sc);
                        for (LONG s = 1; s <= sc; s++) {
                            ITaskFolder* pSub = NULL;
                            hr = pSubs->get_Item(_variant_t(s), &pSub);
                            if (SUCCEEDED(hr) && pSub) folders.push_back(pSub);
                        }
                        pSubs->Release();
                    }
                }

                for (auto& item : toDelete) {
                    hr = item.second->DeleteTask(_bstr_t(item.first.c_str()), 0);
                    if (SUCCEEDED(hr)) {
                        char nameUtf8[512];
                        WideCharToMultiByte(CP_UTF8, 0, item.first.c_str(), -1, nameUtf8, 512, NULL, NULL);
                        log += "[OK] Удалена задача: " + std::string(nameUtf8) + "\n";
                        cancelledCount++;
                    } else {
                        char nameUtf8[512];
                        WideCharToMultiByte(CP_UTF8, 0, item.first.c_str(), -1, nameUtf8, 512, NULL, NULL);
                        if (hr == E_ACCESSDENIED || hr == 0x80070005) {
                            log += "[FAIL] Нет прав для удаления: " + std::string(nameUtf8) + " (нужен запуск от администратора)\n";
                        } else {
                            log += "[FAIL] Не удалось удалить: " + std::string(nameUtf8) + " (hr=" + std::to_string((long)hr) + ")\n";
                        }
                    }
                }

                for (auto* folder : folders) folder->Release();
            }
        }
        pService->Release();
    }

    if (cancelledCount == 0) {
        log += "[INFO] Ничего не найдено для отмены.\n";
    }

    int len = (int)log.length();
    if (len >= logSize) len = logSize - 1;
    memcpy(outLog, log.c_str(), len);
    outLog[len] = '\0';

    return cancelledCount;
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID lpReserved)
{
    switch (reason) {
        case DLL_PROCESS_ATTACH:
            DisableThreadLibraryCalls(hModule);
            break;
        case DLL_PROCESS_DETACH:
            ShutdownPlugin();
            break;
    }
    return TRUE;
}