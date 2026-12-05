// ============================================================================
//  safemode.cpp - GLIDEPATH 0.6.2: safe mode after repeated crashes
// ----------------------------------------------------------------------------
//  Every launch is noted in glidepath_safemode.txt (one section per game exe):
//  Running = 1 at start, and how it ended (the exit code from NtTerminateProcess,
//  or a GPU crash seen by CrashSeen). A launch counts as a crash when it ended
//  with an exception code (0x80000000 and up, Ctrl+C aside), with Unreal's
//  critical-error code 3, with a GPU crash, or without Glidepath seeing it end
//  at all (killed from outside, a fail-fast, a power cut).
//
//  Two crashed launches in a row -> level 1: the game starts with the optional
//  and experimental parts off (stand-in shaders, building ahead, the extra pool
//  kinds, Unreal Engine.ini and console settings, the stats panel, read-ahead,
//  input replay, the hitch recorder...); the traversal fix itself, the shader
//  recorder and the frame-time recorder stay. Two more at level 1 -> level 2:
//  Glidepath stays out of the game entirely (only passes winmm/version calls
//  on), which tells whether the crashes are Glidepath's at all.
//
//  The user's glidepath.ini is never changed: level 1 reads a copy with the
//  overrides (glidepath_safe.ini). Safe mode ends when glidepath.ini is changed
//  (the player or the Manager did something about it) or when the Manager's
//  "Try normal again" sets Level = 0. [Advanced] SafeMode = 0 turns it off.
//
//  Runs from DllMain (kernel32 + CRT only), before the Engine.ini step.
// ============================================================================
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <stdint.h>
#include <stdlib.h>

static char s_state[MAX_PATH] = "";
static char s_sec[MAX_PATH] = "";
static int s_level = 0;
static volatile LONG s_exitNoted = 0;

struct Override { const char* sec; const char* key; const char* val; };
static const Override OVERRIDES[] =
{
    { "Shaders", "Async", "0" }, { "Shaders", "AsyncCompute", "0" }, { "Shaders", "Ahead", "0" },
    { "Shaders", "AheadCompute", "0" }, { "Shaders", "Scout", "0" },
    { "Fix", "SuballocateRenderTargets", "0" }, { "Fix", "SuballocateNotResident", "0" },
    { "Fix", "ZeroedGpuWrittenTextures", "0" }, { "Fix", "RenderTargetsNotZeroed", "0" }, { "Fix", "SuballocateZeroed", "0" },
    { "Advanced", "SuballocateGpuWrittenTextures", "0" }, { "Advanced", "RaiseDirectQueue", "0" },
    { "Advanced", "CacheCores", "0" }, { "Advanced", "LoadD3D12Early", "0" },
    { "Advanced", "DebugLayer", "0" }, { "Advanced", "FakeVramMB", "0" },
    { "FrameRate", "LowLatency", "0" },
    { "Overlay", "Overlay", "0" }, { "Prefetch", "Prefetch", "0" }, { "Input", "Mode", "off" },
    { "Diagnostics", "HitchRecorder", "0" },
    { "UE", "Enabled", "0" }, { "UE", "RemoveBlock", "1" },   // Glidepath's lines come out of the game's Engine.ini
};

static uint64_t FileStamp(const char* path)
{
    WIN32_FILE_ATTRIBUTE_DATA fa;
    if (!GetFileAttributesExA(path, GetFileExInfoStandard, &fa)) return 0;
    return ((uint64_t)fa.ftLastWriteTime.dwHighDateTime << 32) | fa.ftLastWriteTime.dwLowDateTime;
}

static int GetI(const char* key, int def) { return GetPrivateProfileIntA(s_sec, key, def, s_state); }
static void SetI(const char* key, long long v)
{
    char b[32]; _snprintf_s(b, sizeof(b), _TRUNCATE, "%lld", v);
    WritePrivateProfileStringA(s_sec, key, b, s_state);
}
static void SetS(const char* key, const char* v) { WritePrivateProfileStringA(s_sec, key, v, s_state); }

static bool IsCrashCode(DWORD code)
{
    if (code == 0xC000013A) return false;   // STATUS_CONTROL_C_EXIT: closed from its console
    return code >= 0x80000000u || code == 3;   // exceptions; Unreal's exit after a critical error
}

static bool StillRunning(DWORD pid)
{
    if (!pid || pid == GetCurrentProcessId()) return false;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h) return false;
    DWORD code = 0;
    bool alive = GetExitCodeProcess(h, &code) && code == STILL_ACTIVE;
    // the same game? (a pid is reused)
    char a[MAX_PATH] = "", b[MAX_PATH] = "";
    DWORD n = MAX_PATH;
    if (alive && QueryFullProcessImageNameA(h, 0, a, &n) && GetModuleFileNameA(NULL, b, MAX_PATH))
        alive = _stricmp(a, b) == 0;
    CloseHandle(h);
    return alive;
}

// Returns the level for this launch (0 normal, 1 safe, 2 out of the way). effIni gets the ini to
// read: the user's, or the safe copy. summary: a line for the log.
int SafeModeStart(const char* dir, const char* ini, char* effIni, size_t effN, char* summary, size_t sumN)
{
    strncpy_s(effIni, effN, ini, _TRUNCATE);
    summary[0] = 0;
    if (!GetPrivateProfileIntA("Advanced", "SafeMode", 1, ini))
    { _snprintf_s(summary, sumN, _TRUNCATE, "safe mode: off ([Advanced] SafeMode = 0)"); return 0; }
    char test[MAX_PATH];
    _snprintf_s(test, sizeof(test), _TRUNCATE, "%sglidepath_test.txt", dir);
    if (GetFileAttributesA(test) != INVALID_FILE_ATTRIBUTES)
    { _snprintf_s(summary, sumN, _TRUNCATE, "safe mode: not counting crashes (a test run, glidepath_test.txt)"); return 0; }

    _snprintf_s(s_state, sizeof(s_state), _TRUNCATE, "%sglidepath_safemode.txt", dir);
    {
        char exe[MAX_PATH] = "";
        GetModuleFileNameA(NULL, exe, MAX_PATH);
        const char* name = strrchr(exe, '\\') ? strrchr(exe, '\\') + 1 : exe;
        strncpy_s(s_sec, sizeof(s_sec), name, _TRUNCATE);
    }

    int level = GetI("Level", 0), crashes = GetI("Crashes", 0);
    if (level < 0 || level > 2) level = 0;
    char stampTxt[32] = "", reason[160] = "";
    GetPrivateProfileStringA(s_sec, "IniStamp", "0", stampTxt, sizeof(stampTxt), s_state);
    uint64_t stamp = _strtoui64(stampTxt, NULL, 16), now = FileStamp(ini);
    const char* note = "";
    if (level > 0 && stamp && now && stamp != now)
    {
        level = 0; crashes = 0;
        note = " | glidepath.ini changed since safe mode began: normal again";
    }

    // how the last launch ended
    char last[160] = "";
    if (GetI("Running", 0) && !StillRunning((DWORD)GetI("Pid", 0)))
    {
        bool gpu = GetI("GpuCrash", 0) != 0, seen = GetI("HadExit", 0) != 0;
        char codeTxt[32] = "";
        GetPrivateProfileStringA(s_sec, "ExitCode", "0", codeTxt, sizeof(codeTxt), s_state);
        DWORD code = (DWORD)strtoul(codeTxt, NULL, 16);
        bool crash = gpu || !seen || IsCrashCode(code);
        if (gpu) _snprintf_s(last, sizeof(last), _TRUNCATE, "a GPU crash");
        else if (!seen) _snprintf_s(last, sizeof(last), _TRUNCATE, "ended without closing (killed, or a crash Windows ended at once)");
        else if (crash) _snprintf_s(last, sizeof(last), _TRUNCATE, "a crash (exit code 0x%08lX)", code);
        else _snprintf_s(last, sizeof(last), _TRUNCATE, "closed normally");
        crashes = crash ? crashes + 1 : 0;
        if (crash) { SetS("LastCrash", last); }
        if (crashes >= 2 && level < 2)
        {
            ++level;
            crashes = 0;
            _snprintf_s(reason, sizeof(reason), _TRUNCATE, "%s", last);
            SetS("Reason", reason);
            SYSTEMTIME st; GetLocalTime(&st);
            char since[32];
            _snprintf_s(since, sizeof(since), _TRUNCATE, "%04d-%02d-%02d %02d:%02d", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute);
            SetS("Since", since);
            char hex[32]; _snprintf_s(hex, sizeof(hex), _TRUNCATE, "%llX", (unsigned long long)now);
            SetS("IniStamp", hex);
        }
    }
    s_level = level;
    SetI("Level", level);
    SetI("Crashes", crashes);
    SetI("Running", level < 2 ? 1 : 0);   // out of the way: no hooks to see the end, so not counted
    SetI("Pid", GetCurrentProcessId());
    SetI("HadExit", 0); SetS("ExitCode", "0"); SetI("GpuCrash", 0);
    if (level == 0) { SetS("Reason", NULL); SetS("Since", NULL); SetS("IniStamp", NULL); }

    if (level >= 1)
    {
        // the safe copy: the user's settings with the optional parts off
        char safe[MAX_PATH];
        _snprintf_s(safe, sizeof(safe), _TRUNCATE, "%sglidepath_safe.ini", dir);
        if (CopyFileA(ini, safe, FALSE))
        {
            SetFileAttributesA(safe, FILE_ATTRIBUTE_NORMAL);
            for (const Override& o : OVERRIDES) WritePrivateProfileStringA(o.sec, o.key, o.val, safe);
            WritePrivateProfileStringA("UE.Console", NULL, NULL, safe);
            WritePrivateProfileStringA("UE.Commands", NULL, NULL, safe);
            strncpy_s(effIni, effN, safe, _TRUNCATE);
        }
        else level = s_level = 2;   // no copy, no safe settings: stay out of the way
    }

    GetPrivateProfileStringA(s_sec, "Reason", "", reason, sizeof(reason), s_state);
    if (level == 0)
        _snprintf_s(summary, sumN, _TRUNCATE, "safe mode: normal (last launch: %s; %d crash%s in a row)%s",
                    last[0] ? last : "first one noted", crashes, crashes == 1 ? "" : "es", note);
    else if (level == 1)
        _snprintf_s(summary, sumN, _TRUNCATE, "SAFE MODE: the game crashed twice in a row (%s) - this launch reads glidepath_safe.ini: "
                    "stand-in shaders, building ahead, the extra pool kinds, Unreal settings, the stats panel, read-ahead and the "
                    "hitch recorder are off. Change glidepath.ini or use the Manager to go back to normal.", reason);
    else
        _snprintf_s(summary, sumN, _TRUNCATE, "SAFE MODE: still crashing in safe mode (%s) - Glidepath stays out of this game "
                    "until glidepath.ini changes or the Manager turns it back on.", reason);
    return level;
}

// The process is ending (NtTerminateProcess on itself): its exit code, once.
void SafeModeNoteExit(DWORD code)
{
    if (!s_state[0] || s_level >= 2 || InterlockedExchange(&s_exitNoted, 1)) return;
    char hex[16]; _snprintf_s(hex, sizeof(hex), _TRUNCATE, "%lX", code);
    SetS("ExitCode", hex);   // hex: an exception code doesn't fit GetPrivateProfileInt
    SetI("HadExit", 1);
}

// A GPU crash (device removed / hung / reset).
void SafeModeNoteGpuCrash()
{
    if (!s_state[0] || s_level >= 2) return;
    SetI("GpuCrash", 1);
}
