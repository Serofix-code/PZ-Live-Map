#include <windows.h>
#include <tlhelp32.h>

#include <chrono>
#include <filesystem>
#include <iostream>
#include <string>
#include <thread>
#include <vector>

extern "C" int jattach(int pid, int argc, char** argv, int print_output);

namespace {

std::string ToUtf8(const std::wstring& value) {
    if (value.empty()) {
        return {};
    }
    int length = WideCharToMultiByte(
        CP_UTF8, 0, value.c_str(), static_cast<int>(value.size()),
        nullptr, 0, nullptr, nullptr);
    std::string utf8(static_cast<size_t>(length), '\0');
    WideCharToMultiByte(
        CP_UTF8, 0, value.c_str(), static_cast<int>(value.size()),
        utf8.data(), length, nullptr, nullptr);
    return utf8;
}

DWORD FindGameProcess() {
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) {
        return 0;
    }

    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    DWORD processId = 0;
    if (Process32FirstW(snapshot, &entry)) {
        do {
            if (_wcsicmp(entry.szExeFile, L"ProjectZomboid64.exe") == 0) {
                processId = entry.th32ProcessID;
                break;
            }
        } while (Process32NextW(snapshot, &entry));
    }
    CloseHandle(snapshot);
    return processId;
}

std::filesystem::path ExecutableDirectory() {
    std::vector<wchar_t> buffer(32768);
    DWORD length = GetModuleFileNameW(
        nullptr, buffer.data(), static_cast<DWORD>(buffer.size()));
    return std::filesystem::path(std::wstring(buffer.data(), length)).parent_path();
}

std::filesystem::path DefaultOutputPath() {
    wchar_t profile[MAX_PATH]{};
    DWORD length = GetEnvironmentVariableW(L"USERPROFILE", profile, MAX_PATH);
    if (length == 0 || length >= MAX_PATH) {
        return L"PZLiveMap_Player.json";
    }
    return std::filesystem::path(profile) / L"Zomboid" / L"Lua" / L"PZLiveMap_Player.json";
}

void PrintUsage() {
    std::wcout
        << L"PZLiveMap.Loader [--pid process-id] [--agent dll-path] [--output json-path]\n"
        << L"If --pid is omitted, the loader waits for ProjectZomboid64.exe.\n";
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    DWORD processId = 0;
    std::filesystem::path agentPath = ExecutableDirectory() / L"PZLiveMap.NativeAgent.dll";
    std::filesystem::path outputPath = DefaultOutputPath();

    for (int index = 1; index < argc; ++index) {
        const std::wstring argument = argv[index];
        if (argument == L"--pid" && index + 1 < argc) {
            processId = static_cast<DWORD>(_wcstoui64(argv[++index], nullptr, 10));
        } else if (argument == L"--agent" && index + 1 < argc) {
            agentPath = argv[++index];
        } else if (argument == L"--output" && index + 1 < argc) {
            outputPath = argv[++index];
        } else if (argument == L"--help" || argument == L"-h") {
            PrintUsage();
            return 0;
        } else {
            std::wcerr << L"Unknown or incomplete argument: " << argument << L"\n";
            PrintUsage();
            return 2;
        }
    }

    if (!std::filesystem::exists(agentPath)) {
        std::wcerr << L"Native agent was not found: " << agentPath << L"\n";
        return 3;
    }

    while (processId == 0) {
        processId = FindGameProcess();
        if (processId == 0) {
            std::this_thread::sleep_for(std::chrono::milliseconds(500));
        }
    }

    const std::string agentUtf8 = ToUtf8(std::filesystem::absolute(agentPath).wstring());
    const std::string outputUtf8 = ToUtf8(std::filesystem::absolute(outputPath).wstring());
    std::vector<std::string> arguments{
        "load",
        agentUtf8,
        "true",
        outputUtf8
    };
    std::vector<char*> pointers;
    pointers.reserve(arguments.size());
    for (std::string& argument : arguments) {
        pointers.push_back(argument.data());
    }

    std::cout << "Attaching native live-map agent to PID " << processId << "...\n";
    const int result = jattach(
        static_cast<int>(processId),
        static_cast<int>(pointers.size()),
        pointers.data(),
        1);
    if (result != 0) {
        std::cerr << "Native attachment failed with code " << result << ".\n";
        return 10;
    }

    std::cout << "Native live-map agent attached successfully.\n";
    return 0;
}
