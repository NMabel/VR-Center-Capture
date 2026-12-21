#include <windows.h>
#include <tlhelp32.h>
#include <filesystem>
#include <iostream>
#include <string>

namespace
{
    DWORD FindProcessId(const wchar_t* processName)
    {
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return 0;

        PROCESSENTRY32W entry{};
        entry.dwSize = sizeof(entry);
        DWORD pid = 0;

        if (Process32FirstW(snap, &entry))
        {
            do
            {
                if (_wcsicmp(entry.szExeFile, processName) == 0)
                {
                    pid = entry.th32ProcessID;
                    break;
                }
            } while (Process32NextW(snap, &entry));
        }
        CloseHandle(snap);
        return pid;
    }

    bool IsModuleLoaded(DWORD pid, const wchar_t* moduleName)
    {
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
        if (snap == INVALID_HANDLE_VALUE)
            return false;

        MODULEENTRY32W entry{};
        entry.dwSize = sizeof(entry);
        bool found = false;
        if (Module32FirstW(snap, &entry))
        {
            do
            {
                if (_wcsicmp(entry.szModule, moduleName) == 0)
                {
                    found = true;
                    break;
                }
            } while (Module32NextW(snap, &entry));
        }
        CloseHandle(snap);
        return found;
    }

    bool InjectDll(DWORD pid, const std::wstring& dllPath)
    {
        HANDLE hProc = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);

        if (!hProc)
        {
            std::wcerr << L"[ERROR] Failed to open target process (PID " << pid << L"). Error: " << GetLastError() << L"\n";
            return false;
        }

        const SIZE_T bytes = (dllPath.size() + 1) * sizeof(wchar_t);
        void* remoteMem = VirtualAllocEx(hProc, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!remoteMem)
        {
            std::wcerr << L"[ERROR] VirtualAllocEx failed. Error: " << GetLastError() << L"\n";
            CloseHandle(hProc);
            return false;
        }

        if (!WriteProcessMemory(hProc, remoteMem, dllPath.c_str(), bytes, nullptr))
        {
            std::wcerr << L"[ERROR] WriteProcessMemory failed. Error: " << GetLastError() << L"\n";
            VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
            CloseHandle(hProc);
            return false;
        }

        HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        auto loadLibAddr = reinterpret_cast<LPTHREAD_START_ROUTINE>(GetProcAddress(kernel32, "LoadLibraryW"));

        HANDLE hThread = CreateRemoteThread(hProc, nullptr, 0, loadLibAddr, remoteMem, 0, nullptr);
        if (!hThread)
        {
            std::wcerr << L"[ERROR] CreateRemoteThread failed. Error: " << GetLastError() << L"\n";
            VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
            CloseHandle(hProc);
            return false;
        }

        WaitForSingleObject(hThread, 5000);
        DWORD exitCode = 0;
        GetExitCodeThread(hThread, &exitCode);

        CloseHandle(hThread);
        VirtualFreeEx(hProc, remoteMem, 0, MEM_RELEASE);
        CloseHandle(hProc);

        return exitCode != 0;
    }

    bool ParsePid(const std::wstring& text, DWORD& pid)
    {
        if (text.empty()) return false;
        for (wchar_t c : text)
            if (c < L'0' || c > L'9') return false;
        unsigned long value = wcstoul(text.c_str(), nullptr, 10);
        if (value == 0 || value > 0xFFFFFFFFul) return false;
        pid = static_cast<DWORD>(value);
        return true;
    }
}

int wmain(int argc, wchar_t* argv[])
{
    std::filesystem::path exeDir = std::filesystem::path(argv[0]).parent_path();
    std::wstring dllArg, procArg = L"vrcompositor.exe";

    // Usage:
    //   VMTInjector.exe                                 -> VMTHook.dll into vrcompositor.exe
    //   VMTInjector.exe <dllPath> [processName|pid]     -> legacy positional form
    //   VMTInjector.exe --dll <dllPath> --process <name|pid>
    for (int i = 1; i < argc; ++i)
    {
        std::wstring arg = argv[i];
        if (arg == L"--dll" && i + 1 < argc)
            dllArg = argv[++i];
        else if (arg == L"--process" && i + 1 < argc)
            procArg = argv[++i];
        else if (arg == L"--help" || arg == L"-h")
        {
            std::wcout << L"Usage: VMTInjector.exe [--dll <dll>] [--process <name|pid>]\n"
                       << L"  --dll       DLL to inject (default: VMTHook.dll)\n"
                       << L"  --process   target process name or PID (default: vrcompositor.exe)\n";
            return 0;
        }
        else if (dllArg.empty())
            dllArg = arg;
        else if (procArg == L"vrcompositor.exe")
            procArg = arg;
        else
        {
            std::wcerr << L"[ERROR] Unexpected argument: " << arg << L"\n";
            return 2;
        }
    }

    std::filesystem::path dllPath = dllArg.empty()
        ? (exeDir / L"VMTHook.dll")
        : std::filesystem::path(dllArg);
    if (dllPath.is_relative())
        dllPath = std::filesystem::current_path() / dllPath;
    dllPath = std::filesystem::weakly_canonical(dllPath);
    if (!std::filesystem::exists(dllPath))
    {
        std::wcerr << L"[ERROR] DLL not found: " << dllPath.wstring() << L"\n";
        return 1;
    }

    DWORD pid = 0;
    std::wstring targetText = procArg;
    if (!ParsePid(procArg, pid))
    {
        std::wstring exeName = procArg;
        if (exeName.size() < 4 || _wcsicmp(exeName.c_str() + exeName.size() - 4, L".exe") != 0)
            exeName += L".exe";
        pid = FindProcessId(exeName.c_str());
        if (pid == 0)
        {
            std::wcerr << L"[ERROR] Process not found: " << exeName << L"\n";
            return 1;
        }
        targetText = exeName;
    }

    std::wstring moduleName = dllPath.filename().wstring();
    if (IsModuleLoaded(pid, moduleName.c_str()))
    {
        std::wcout << L"[OK] " << moduleName << L" is already loaded in " << targetText
                   << L" (PID " << pid << L").\n";
        return 0;
    }

    std::wcout << L"[INFO] Found " << targetText << L" (PID " << pid << L"). Injecting " << moduleName << L"...\n";
    if (InjectDll(pid, dllPath.wstring()))
    {
        std::wcout << L"[OK] " << moduleName << L" loaded into PID " << pid << L".\n";
        return 0;
    }

    std::wcerr << L"[ERROR] Injection failed.\n";
    return 1;
}
