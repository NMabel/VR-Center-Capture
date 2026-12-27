#pragma once
#include <windows.h>
#include <cwchar>

// The injected modules can outlive the desktop. A stale lease must be cheap.
struct CaptureDemand {
    HANDLE map{};
    volatile DWORD* words{};
    int slot{};
    void init(int index) {
        slot=index;
        wchar_t name[80]=L"Local\\VMT_Demand_v1";
        if(index==1 && GetEnvironmentVariableW(L"VMT_TEST_DEMAND",nullptr,0))
            swprintf_s(name,L"Local\\VMT_Demand_Test_%lu",GetCurrentProcessId());
        map=CreateFileMappingW(INVALID_HANDLE_VALUE,nullptr,PAGE_READWRITE,0,8,name);
        if(map)words=static_cast<volatile DWORD*>(MapViewOfFile(map,FILE_MAP_READ|FILE_MAP_WRITE,0,0,8));
    }
    bool active() const {
        DWORD t=words ? words[slot] : 0;
        return t && DWORD(GetTickCount64())-t<1500;
    }
    ~CaptureDemand() {
        if(words)UnmapViewOfFile(const_cast<const DWORD*>(words));
        if(map)CloseHandle(map);
    }
};
