/*
 * yuSnip lightweight native Win32 launcher (yuSnip.exe, ~20 KB).
 *
 * - Static import: KERNEL32.dll ONLY (no CRT, no USER32, no win32k init).
 * - Fast path: when a running instance listens on \\.\pipe\yuSnip_IPC_Pipe and
 *   no launch-relay marker is present, writes the command directly and exits(2).
 * - Cold/fallback path: launches <launcherDir>\app\yuSnip.Core.exe with the
 *   exact original trailing arguments and inherited working directory.
 *
 * Compile: cl.exe /c /O2 /GS- /Zl /TC /nologo launcher.c
 * Link:    link.exe /SUBSYSTEM:WINDOWS /ENTRY:YuSnipLauncherEntry /NODEFAULTLIB
 *                   kernel32.lib /OPT:REF /OPT:ICF /NOLOGO launcher.obj launcher.res
 */

typedef void* HANDLE;
typedef unsigned short WCHAR;
typedef unsigned int DWORD;
typedef int BOOL;
typedef long long LONGLONG;
typedef unsigned long long SIZE_T;
typedef long long LONG_PTR;

typedef union _LARGE_INT_MIN {
    struct {
        DWORD LowPart;
        int HighPart;
    };
    LONGLONG QuadPart;
} LARGE_INT_MIN;

typedef struct _STARTUPINFOW_MIN {
    DWORD cb;
    DWORD pad0;
    WCHAR* lpReserved;
    WCHAR* lpDesktop;
    WCHAR* lpTitle;
    DWORD dwX;
    DWORD dwY;
    DWORD dwXSize;
    DWORD dwYSize;
    DWORD dwXCountChars;
    DWORD dwYCountChars;
    DWORD dwFillAttribute;
    DWORD dwFlags;
    unsigned short wShowWindow;
    unsigned short cbReserved2;
    DWORD pad1;
    unsigned char* lpReserved2;
    HANDLE hStdInput;
    HANDLE hStdOutput;
    HANDLE hStdError;
} STARTUPINFOW_MIN;

typedef struct _PROCESS_INFO_MIN {
    HANDLE hProcess;
    HANDLE hThread;
    DWORD dwProcessId;
    DWORD dwThreadId;
} PROCESS_INFO_MIN;

#define INVALID_HANDLE_VAL   ((HANDLE)(LONG_PTR)-1)
#define GENERIC_READ_FLAG    0x80000000u
#define GENERIC_WRITE_FLAG   0x40000000u
#define FILE_SHARE_ALL       0x00000007u
#define OPEN_EXISTING_DISP   3u
#define FILE_ATTR_NORMAL     0x00000080u
#define PIPE_SQOS_IDENT      0x00110000u
#define ERROR_PIPE_BUSY_CODE 231u
#define CP_UTF8_CODE         65001u
#define MAX_FAST_ARGS        64
#define MAX_FILE_BYTES       1048576
#define MAX_PAYLOAD_BYTES    (4 * 1024 * 1024)
#define CORE_REL_PATH_LEN    19 /* \app\yuSnip.Core.exe = 20 chars */

__declspec(dllimport) const WCHAR* __stdcall GetCommandLineW(void);
__declspec(dllimport) DWORD __stdcall GetModuleFileNameW(HANDLE hModule, WCHAR* lpFilename, DWORD nSize);
__declspec(dllimport) HANDLE __stdcall CreateFileW(
    const WCHAR* lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode,
    void* lpSecurityAttributes, DWORD dwCreationDisposition,
    DWORD dwFlagsAndAttributes, HANDLE hTemplateFile);
__declspec(dllimport) BOOL __stdcall WaitNamedPipeW(const WCHAR* lpNamedPipeName, DWORD nTimeOut);
__declspec(dllimport) BOOL __stdcall WriteFile(
    HANDLE hFile, const void* lpBuffer, DWORD nNumberOfBytesToWrite,
    DWORD* lpNumberOfBytesWritten, void* lpOverlapped);
__declspec(dllimport) BOOL __stdcall ReadFile(
    HANDLE hFile, void* lpBuffer, DWORD nNumberOfBytesToRead,
    DWORD* lpNumberOfBytesRead, void* lpOverlapped);
__declspec(dllimport) BOOL __stdcall GetFileSizeEx(HANDLE hFile, LARGE_INT_MIN* lpFileSize);
__declspec(dllimport) BOOL __stdcall CloseHandle(HANDLE hObject);
__declspec(dllimport) int __stdcall WideCharToMultiByte(
    unsigned int CodePage, DWORD dwFlags, const WCHAR* lpWideCharStr, int cchWideChar,
    char* lpMultiByteStr, int cbMultiByte, const char* lpDefaultChar, BOOL* lpUsedDefaultChar);
__declspec(dllimport) BOOL __stdcall CreateProcessW(
    const WCHAR* lpApplicationName, WCHAR* lpCommandLine,
    void* lpProcessAttributes, void* lpThreadAttributes,
    BOOL bInheritHandles, DWORD dwCreationFlags, void* lpEnvironment,
    const WCHAR* lpCurrentDirectory, STARTUPINFOW_MIN* lpStartupInfo,
    PROCESS_INFO_MIN* lpProcessInformation);
__declspec(dllimport) DWORD __stdcall GetLastError(void);
__declspec(dllimport) void __stdcall ExitProcess(unsigned int uExitCode);
__declspec(dllimport) HANDLE __stdcall GetProcessHeap(void);
__declspec(dllimport) void* __stdcall HeapAlloc(HANDLE hHeap, DWORD dwFlags, SIZE_T dwBytes);
__declspec(dllimport) BOOL __stdcall HeapFree(HANDLE hHeap, DWORD dwFlags, void* lpMem);

static int ys_wlen(const WCHAR* s) {
    int n = 0;
    while (s[n] != 0) n++;
    return n;
}

static WCHAR ys_ascii_lower(WCHAR c) {
    if (c >= L'A' && c <= L'Z') return (WCHAR)(c + (L'a' - L'A'));
    return c;
}

static int ys_wstr_ieq(const WCHAR* a, const WCHAR* b) {
    for (;;) {
        WCHAR ca = ys_ascii_lower(*a++);
        WCHAR cb = ys_ascii_lower(*b++);
        if (ca != cb) return 0;
        if (ca == 0) return 1;
    }
}

static int ys_is_space(WCHAR c) {
    return (c == L' ' || c == L'\t' || c == L'\r' || c == L'\n');
}

static void ys_zero_bytes(void* ptr, SIZE_T count) {
    volatile unsigned char* p = (volatile unsigned char*)ptr;
    SIZE_T i;
    for (i = 0; i < count; i++) {
        p[i] = 0;
    }
}

static void ys_copy_wchars(WCHAR* dst, const WCHAR* src, int count) {
    int i;
    for (i = 0; i < count; i++) {
        dst[i] = src[i];
    }
}

static const WCHAR* ys_find_cmdline_tail(const WCHAR* cmd) {
    const WCHAR* p = cmd;
    int inQuote = 0;
    while (*p != 0 && ys_is_space(*p)) p++;
    while (*p != 0) {
        if (*p == L'"') {
            inQuote = !inQuote;
            p++;
        } else if (!inQuote && ys_is_space(*p)) {
            break;
        } else {
            p++;
        }
    }
    return p;
}

/*
 * MSVC / Windows command-line tokenizer.
 * Returns argc on success, or -1 if token count exceeds maxArgs.
 */
static int ys_parse_cmdline(const WCHAR* cmd, WCHAR* outBuf, const WCHAR** argv, int maxArgs) {
    int argc = 0;
    const WCHAR* p = cmd;
    WCHAR* dst = outBuf;

    while (*p != 0 && ys_is_space(*p)) p++;
    if (*p == 0) return 0;

    /* argv[0] */
    {
        int inQuote = 0;
        argv[argc++] = dst;
        while (*p != 0) {
            if (*p == L'"') {
                inQuote = !inQuote;
                p++;
            } else if (!inQuote && ys_is_space(*p)) {
                break;
            } else {
                *dst++ = *p++;
            }
        }
        *dst++ = 0;
    }

    for (;;) {
        while (*p != 0 && ys_is_space(*p)) p++;
        if (*p == 0) break;

        if (argc >= maxArgs) return -1;
        argv[argc++] = dst;

        {
            int inQuote = 0;
            while (*p != 0) {
                int bsCount = 0;
                while (*p == L'\\') {
                    bsCount++;
                    p++;
                }

                if (*p == L'"') {
                    int k;
                    for (k = 0; k < bsCount / 2; k++) {
                        *dst++ = L'\\';
                    }
                    if ((bsCount & 1) != 0) {
                        *dst++ = L'"';
                        p++;
                    } else if (inQuote && p[1] == L'"') {
                        *dst++ = L'"';
                        p += 2;
                    } else {
                        inQuote = !inQuote;
                        p++;
                    }
                } else {
                    int k;
                    for (k = 0; k < bsCount; k++) {
                        *dst++ = L'\\';
                    }
                    if (*p == 0 || (!inQuote && ys_is_space(*p))) {
                        break;
                    }
                    *dst++ = *p++;
                }
            }
        }
        *dst++ = 0;
    }

    return argc;
}

static int ys_is_launch_marker(const WCHAR* arg) {
    return ys_wstr_ieq(arg, L"-admin-relay")
        || ys_wstr_ieq(arg, L"-autostart-elevated")
        || ys_wstr_ieq(arg, L"-deadmin-relay")
        || ys_wstr_ieq(arg, L"-restart-relay");
}

static int ys_write_all(HANDLE hPipe, const unsigned char* data, int length) {
    int offset = 0;
    while (offset < length) {
        DWORD written = 0;
        if (!WriteFile(hPipe, data + offset, (DWORD)(length - offset), &written, 0) || written == 0) {
            return 0;
        }
        offset += (int)written;
    }
    return 1;
}

static int ys_try_send_pipe(const unsigned char* data, int length) {
    static const WCHAR pipePath[] = L"\\\\.\\pipe\\yuSnip_IPC_Pipe";
    HANDLE hPipe;
    int ok;

    if (!data || length <= 0 || length > MAX_PAYLOAD_BYTES) return 0;

    hPipe = CreateFileW(
        pipePath,
        GENERIC_WRITE_FLAG,
        0,
        0,
        OPEN_EXISTING_DISP,
        PIPE_SQOS_IDENT,
        0);

    if (hPipe == INVALID_HANDLE_VAL && GetLastError() == ERROR_PIPE_BUSY_CODE) {
        if (WaitNamedPipeW(pipePath, 150u)) {
            hPipe = CreateFileW(
                pipePath,
                GENERIC_WRITE_FLAG,
                0,
                0,
                OPEN_EXISTING_DISP,
                PIPE_SQOS_IDENT,
                0);
        }
    }

    if (hPipe == INVALID_HANDLE_VAL || hPipe == 0) return 0;

    ok = ys_write_all(hPipe, data, length);
    CloseHandle(hPipe);
    return ok;
}

static unsigned int ys_launch_core(const WCHAR* cmdLine) {
    static const WCHAR relCore[] = L"\\app\\yuSnip.Core.exe";
    const int relLen = 20;
    HANDLE heap = GetProcessHeap();
    WCHAR* exePath = 0;
    DWORD cap = 512;
    DWORD len = 0;
    int lastSlash = -1;
    int i;
    const WCHAR* tail;
    int tailLen;
    WCHAR* corePath = 0;
    WCHAR* childCmd = 0;
    int coreLen;
    STARTUPINFOW_MIN si;
    PROCESS_INFO_MIN pi;
    BOOL ok;

    for (;;) {
        if (exePath) HeapFree(heap, 0, exePath);
        exePath = (WCHAR*)HeapAlloc(heap, 0, (SIZE_T)cap * sizeof(WCHAR));
        if (!exePath) return 1u;
        len = GetModuleFileNameW(0, exePath, cap);
        if (len == 0) {
            HeapFree(heap, 0, exePath);
            return 1u;
        }
        if (len < cap - 1) break;
        if (cap >= 32768) {
            HeapFree(heap, 0, exePath);
            return 1u;
        }
        cap *= 2;
    }

    for (i = 0; i < (int)len; i++) {
        if (exePath[i] == L'\\' || exePath[i] == L'/') lastSlash = i;
    }
    if (lastSlash < 0) {
        HeapFree(heap, 0, exePath);
        return 1u;
    }

    coreLen = lastSlash + relLen;
    corePath = (WCHAR*)HeapAlloc(heap, 0, (SIZE_T)(coreLen + 1) * sizeof(WCHAR));
    if (!corePath) {
        HeapFree(heap, 0, exePath);
        return 1u;
    }
    ys_copy_wchars(corePath, exePath, lastSlash);
    ys_copy_wchars(corePath + lastSlash, relCore, relLen);
    corePath[coreLen] = 0;

    tail = cmdLine ? ys_find_cmdline_tail(cmdLine) : L"";
    tailLen = ys_wlen(tail);

    /* "<corePath>"<tail>\0 */
    childCmd = (WCHAR*)HeapAlloc(heap, 0, (SIZE_T)(1 + coreLen + 1 + tailLen + 1) * sizeof(WCHAR));
    if (!childCmd) {
        HeapFree(heap, 0, corePath);
        HeapFree(heap, 0, exePath);
        return 1u;
    }
    childCmd[0] = L'"';
    ys_copy_wchars(childCmd + 1, corePath, coreLen);
    childCmd[1 + coreLen] = L'"';
    if (tailLen > 0) {
        ys_copy_wchars(childCmd + 2 + coreLen, tail, tailLen);
    }
    childCmd[2 + coreLen + tailLen] = 0;

    ys_zero_bytes(&si, sizeof(si));
    ys_zero_bytes(&pi, sizeof(pi));
    si.cb = (DWORD)sizeof(si);

    ok = CreateProcessW(corePath, childCmd, 0, 0, 0, 0, 0, 0, &si, &pi);

    HeapFree(heap, 0, childCmd);
    HeapFree(heap, 0, corePath);
    HeapFree(heap, 0, exePath);

    if (!ok) return 1u;

    if (pi.hThread) CloseHandle(pi.hThread);
    if (pi.hProcess) CloseHandle(pi.hProcess);
    return 0u;
}

void __cdecl YuSnipLauncherEntry(void) {
    const WCHAR* cmdLine;
    int cmdLen;
    WCHAR stackChars[512];
    WCHAR* charBuf = stackChars;
    int charBufOnHeap = 0;
    const WCHAR* argv[MAX_FAST_ARGS];
    int argc;
    int i;
    const WCHAR* actionArg = 0;
    const WCHAR* scriptArg = 0;
    const WCHAR* fileArg = 0;
    unsigned char stackUtf8[1024];
    unsigned char* payloadBuf = 0;
    int payloadOnHeap = 0;
    int payloadLen = 0;
    HANDLE heap = 0;

    cmdLine = GetCommandLineW();
    if (!cmdLine) {
        ExitProcess(ys_launch_core(0));
    }

    cmdLen = ys_wlen(cmdLine);
    if (cmdLen + 2 > (int)(sizeof(stackChars) / sizeof(stackChars[0]))) {
        heap = GetProcessHeap();
        charBuf = (WCHAR*)HeapAlloc(heap, 0, (SIZE_T)(cmdLen + 2) * sizeof(WCHAR));
        if (!charBuf) {
            ExitProcess(ys_launch_core(cmdLine));
        }
        charBufOnHeap = 1;
    }

    argc = ys_parse_cmdline(cmdLine, charBuf, argv, MAX_FAST_ARGS);
    if (argc < 0) goto launch_core;

    for (i = 1; i < argc; i++) {
        if (ys_is_launch_marker(argv[i])) {
            goto launch_core;
        }
    }

    for (i = 1; i < argc; i++) {
        const WCHAR* arg = argv[i];
        if (!actionArg && (ys_wstr_ieq(arg, L"-a") || ys_wstr_ieq(arg, L"--action"))) {
            if (i + 1 < argc && argv[i + 1][0] != 0) {
                actionArg = argv[i + 1];
            }
        } else if (!scriptArg && ys_wstr_ieq(arg, L"-r")) {
            if (i + 1 < argc && argv[i + 1][0] != 0) {
                scriptArg = argv[i + 1];
            }
        } else if (!fileArg && ys_wstr_ieq(arg, L"-f")) {
            if (i + 1 < argc && argv[i + 1][0] != 0) {
                fileArg = argv[i + 1];
            }
        }
    }

    if (actionArg) {
        static const unsigned char prefix[] = { 'a', 'c', 't', 'i', 'o', 'n', ':' };
        int wlen = ys_wlen(actionArg);
        int utf8Len = WideCharToMultiByte(CP_UTF8_CODE, 0, actionArg, wlen, 0, 0, 0, 0);
        int totalLen;
        if (utf8Len <= 0 || utf8Len > MAX_PAYLOAD_BYTES - 7) goto launch_core;
        totalLen = 7 + utf8Len;
        if (totalLen <= (int)sizeof(stackUtf8)) {
            payloadBuf = stackUtf8;
        } else {
            if (!heap) heap = GetProcessHeap();
            payloadBuf = (unsigned char*)HeapAlloc(heap, 0, (SIZE_T)totalLen);
            if (!payloadBuf) goto launch_core;
            payloadOnHeap = 1;
        }
        for (i = 0; i < 7; i++) payloadBuf[i] = prefix[i];
        if (WideCharToMultiByte(CP_UTF8_CODE, 0, actionArg, wlen, (char*)(payloadBuf + 7), utf8Len, 0, 0) != utf8Len) {
            goto launch_core;
        }
        payloadLen = totalLen;
    } else if (scriptArg) {
        int wlen = ys_wlen(scriptArg);
        int utf8Len = WideCharToMultiByte(CP_UTF8_CODE, 0, scriptArg, wlen, 0, 0, 0, 0);
        if (utf8Len <= 0 || utf8Len > MAX_PAYLOAD_BYTES) goto launch_core;
        if (utf8Len <= (int)sizeof(stackUtf8)) {
            payloadBuf = stackUtf8;
        } else {
            if (!heap) heap = GetProcessHeap();
            payloadBuf = (unsigned char*)HeapAlloc(heap, 0, (SIZE_T)utf8Len);
            if (!payloadBuf) goto launch_core;
            payloadOnHeap = 1;
        }
        if (WideCharToMultiByte(CP_UTF8_CODE, 0, scriptArg, wlen, (char*)payloadBuf, utf8Len, 0, 0) != utf8Len) {
            goto launch_core;
        }
        payloadLen = utf8Len;
    } else if (fileArg) {
        HANDLE hFile;
        LARGE_INT_MIN fileSize;
        int totalRead = 0;
        int targetLen;

        hFile = CreateFileW(fileArg, GENERIC_READ_FLAG, FILE_SHARE_ALL, 0, OPEN_EXISTING_DISP, FILE_ATTR_NORMAL, 0);
        if (hFile == INVALID_HANDLE_VAL || hFile == 0) goto launch_core;

        if (!GetFileSizeEx(hFile, &fileSize) || fileSize.QuadPart < 1 || fileSize.QuadPart > MAX_FILE_BYTES) {
            CloseHandle(hFile);
            goto launch_core;
        }

        targetLen = (int)fileSize.QuadPart;
        if (!heap) heap = GetProcessHeap();
        payloadBuf = (unsigned char*)HeapAlloc(heap, 0, (SIZE_T)targetLen);
        if (!payloadBuf) {
            CloseHandle(hFile);
            goto launch_core;
        }
        payloadOnHeap = 1;

        while (totalRead < targetLen) {
            DWORD chunk = 0;
            if (!ReadFile(hFile, payloadBuf + totalRead, (DWORD)(targetLen - totalRead), &chunk, 0) || chunk == 0) {
                CloseHandle(hFile);
                goto launch_core;
            }
            totalRead += (int)chunk;
        }
        CloseHandle(hFile);

        if (totalRead >= 2 && ((payloadBuf[0] == 0xFF && payloadBuf[1] == 0xFE) || (payloadBuf[0] == 0xFE && payloadBuf[1] == 0xFF))) {
            goto launch_core;
        }
        payloadLen = totalRead;
    } else if (argc <= 1) {
        static const unsigned char defaultCmd[] = "yuSnip.screenShot();";
        payloadBuf = (unsigned char*)defaultCmd;
        payloadLen = 20;
    } else {
        goto launch_core;
    }

    if (ys_try_send_pipe(payloadBuf, payloadLen)) {
        ExitProcess(2u);
    }

launch_core:
    if (payloadOnHeap && payloadBuf) {
        HeapFree(heap, 0, payloadBuf);
    }
    if (charBufOnHeap && charBuf) {
        HeapFree(heap, 0, charBuf);
    }
    ExitProcess(ys_launch_core(cmdLine));
}
