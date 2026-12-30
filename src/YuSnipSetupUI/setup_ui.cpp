// yuSnip Native Win32 + Direct2D/DirectWrite Custom Installer Shell
// Matches Direction A (Graphic Poster) + Minimal Resolve Completed page.
// Zero external DLL dependencies, zero WebView2, PerMonitorV2 DPI aware.

#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#define WIN32_LEAN_AND_MEAN

#include <windows.h>
#include <windowsx.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <objbase.h>
#include <tlhelp32.h>
#include <d2d1.h>
#include <dwrite.h>
#include <dwrite_1.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "brand_glyph.h"

#ifndef YUSNIP_VERSION_STR
#define YUSNIP_VERSION_STR L"1.6.13"
#endif

// Helper to stringify ANSI macro if passed as /DYUSNIP_VERSION_ANSI=...
#ifdef YUSNIP_VERSION_ANSI
#define YUSNIP_WIDE2(x) L##x
#define YUSNIP_WIDE(x) YUSNIP_WIDE2(x)
#undef YUSNIP_VERSION_STR
#define YUSNIP_VERSION_STR YUSNIP_WIDE(YUSNIP_VERSION_ANSI)
#endif

static constexpr char PAYLOAD_MAGIC[8] = { 'Y', 'S', 'S', 'E', 'T', 'U', 'P', '1' };

#pragma pack(push, 1)
struct PayloadFooter {
    char magic[8];
    uint64_t offset;
    uint64_t length;
};
#pragma pack(pop)
static_assert(sizeof(PayloadFooter) == 24, "PayloadFooter must be 24 bytes");

// Layout constants (DIPs)
static constexpr float WIN_W = 740.0f;
static constexpr float WIN_H = 452.0f;
static constexpr float SHADOW_PAD = 24.0f;
static constexpr float CANVAS_W = WIN_W + SHADOW_PAD * 2.0f; // 788
static constexpr float CANVAS_H = WIN_H + SHADOW_PAD * 2.0f; // 500
static constexpr float STAGE_W = 300.0f;
static constexpr float WIN_RADIUS = 26.0f;

static constexpr float PANE_X = STAGE_W;
static constexpr float PANE_PAD_L = 38.0f;
static constexpr float PANE_PAD_R = 38.0f;
static constexpr float PANE_PAD_T = 36.0f;
static constexpr float PANE_PAD_B = 30.0f;
static constexpr float CONTENT_X = PANE_X + PANE_PAD_L;                  // 338
static constexpr float CONTENT_R = WIN_W - PANE_PAD_R;                   // 702
static constexpr float CONTENT_W = CONTENT_R - CONTENT_X;                // 364

static constexpr UINT WM_APP_PROGRESS = WM_APP + 10;
static constexpr UINT WM_APP_DONE     = WM_APP + 11;
static constexpr UINT WM_APP_ERROR    = WM_APP + 12;
static constexpr UINT WM_APP_CANCELED = WM_APP + 13;
static constexpr UINT_PTR TIMER_ANIM  = 1;

enum class ViewState {
    Initial,
    Migrate,
    Installing,
    Done,
    Error
};

enum class HitId {
    None,
    MinBtn,
    CloseBtn,
    ChangeDir,
    ToggleDesktop,
    TogglePath,
    ToggleAutostart,
    PrimaryAction,
    SecondaryClose,
    OpenInstallDir,
    OpenLogFile,
    ErrorBack,
    DragArea
};

struct ColorTheme {
    D2D1_COLOR_F panelBg;
    D2D1_COLOR_F fieldBg;
    D2D1_COLOR_F rule;
    D2D1_COLOR_F ruleStrong;
    D2D1_COLOR_F ink;
    D2D1_COLOR_F ink2;
    D2D1_COLOR_F muted;
    D2D1_COLOR_F subtle;
    D2D1_COLOR_F brand;
    D2D1_COLOR_F brandHover;
    D2D1_COLOR_F brandPressed;
    D2D1_COLOR_F vermilion;
    D2D1_COLOR_F ok;
    D2D1_COLOR_F track;
    D2D1_COLOR_F toggleOff;
    D2D1_COLOR_F stageA;
    D2D1_COLOR_F stageB;
    D2D1_COLOR_F stageGlow;
    D2D1_COLOR_F dangerHover;
    float shadowAlphaScale;
};

static D2D1_COLOR_F Hex(uint32_t rgb, float a = 1.0f) {
    return D2D1::ColorF(
        ((rgb >> 16) & 0xFF) / 255.0f,
        ((rgb >> 8) & 0xFF) / 255.0f,
        (rgb & 0xFF) / 255.0f,
        a
    );
}

static ColorTheme MakeLightTheme() {
    ColorTheme t{};
    t.panelBg      = Hex(0xF9F8F3);
    t.fieldBg      = Hex(0xFFFFFF);
    t.rule         = Hex(0xE2E0D6);
    t.ruleStrong   = Hex(0xCECCC0);
    t.ink          = Hex(0x1E1D1A);
    t.ink2         = Hex(0x4A4842);
    t.muted        = Hex(0x6F6C64);
    t.subtle       = Hex(0x96938A);
    t.brand        = Hex(0x2A10A8);
    t.brandHover   = Hex(0x3B20C2);
    t.brandPressed = Hex(0x1E0A80);
    t.vermilion    = Hex(0xB8422B);
    t.ok           = Hex(0x2D6A4F);
    t.track        = Hex(0xE3E1D8);
    t.toggleOff    = Hex(0xD6D3C9);
    t.stageA       = Hex(0x161133);
    t.stageB       = Hex(0x0E0B22);
    t.stageGlow    = Hex(0x4A34D6, 0.24f);
    t.dangerHover  = Hex(0xB8422B, 0.11f);
    t.shadowAlphaScale = 1.0f;
    return t;
}

static ColorTheme MakeDarkTheme() {
    ColorTheme t{};
    t.panelBg      = Hex(0x18171C);
    t.fieldBg      = Hex(0x212026);
    t.rule         = Hex(0x2D2B33);
    t.ruleStrong   = Hex(0x3E3C46);
    t.ink          = Hex(0xF2F0E9);
    t.ink2         = Hex(0xC9C6BE);
    t.muted        = Hex(0x98948C);
    t.subtle       = Hex(0x6E6B64);
    t.brand        = Hex(0x7E70FF);
    t.brandHover   = Hex(0x9084FF);
    t.brandPressed = Hex(0x6A5BF0);
    t.vermilion    = Hex(0xE57A63);
    t.ok           = Hex(0x5EC282);
    t.track        = Hex(0x2D2B33);
    t.toggleOff    = Hex(0x3A3842);
    t.stageA       = Hex(0x110E26);
    t.stageB       = Hex(0x090817);
    t.stageGlow    = Hex(0x7060E8, 0.22f);
    t.dangerHover  = Hex(0xE57A63, 0.18f);
    t.shadowAlphaScale = 2.0f;
    return t;
}

static D2D1_COLOR_F LerpColor(D2D1_COLOR_F a, D2D1_COLOR_F b, float t) {
    t = std::max(0.0f, std::min(1.0f, t));
    return D2D1::ColorF(
        a.r + (b.r - a.r) * t,
        a.g + (b.g - a.g) * t,
        a.b + (b.b - a.b) * t,
        a.a + (b.a - a.a) * t
    );
}

// ---------------------------------------------------------------------------
// Utility Helpers
// ---------------------------------------------------------------------------
static std::wstring GetSelfExePath() {
    std::wstring buf(MAX_PATH, L'\0');
    for (;;) {
        DWORD n = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
        if (n == 0) return L"";
        if (n < buf.size() - 1) {
            buf.resize(n);
            return buf;
        }
        buf.resize(buf.size() * 2);
    }
}

static std::wstring GetDirectoryName(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    if (pos == std::wstring::npos) return L"";
    if (pos == 2 && path.size() >= 3 && path[1] == L':') return path.substr(0, 3);
    return path.substr(0, pos);
}

static std::wstring GetFileNamePart(const std::wstring& path) {
    size_t pos = path.find_last_of(L"\\/");
    if (pos == std::wstring::npos) return path;
    return path.substr(pos + 1);
}

static std::wstring TrimTrailingSlash(std::wstring p) {
    while (p.size() > 3 && (p.back() == L'\\' || p.back() == L'/')) {
        p.pop_back();
    }
    return p;
}

static std::wstring NormalizeLongPath(const std::wstring& path) {
    if (path.empty()) return path;
    DWORD needed = GetLongPathNameW(path.c_str(), nullptr, 0);
    if (needed == 0) return TrimTrailingSlash(path);
    std::wstring buf(needed, L'\0');
    DWORD got = GetLongPathNameW(path.c_str(), buf.data(), needed);
    if (got == 0 || got >= needed) return TrimTrailingSlash(path);
    buf.resize(got);
    return TrimTrailingSlash(buf);
}

static bool PathsEqualInsensitive(const std::wstring& a, const std::wstring& b) {
    return _wcsicmp(NormalizeLongPath(a).c_str(), NormalizeLongPath(b).c_str()) == 0;
}

static std::wstring ToLowerCopy(std::wstring s) {
    CharLowerBuffW(s.data(), static_cast<DWORD>(s.size()));
    return s;
}

static bool StartsWithInsensitive(const std::wstring& s, const std::wstring& prefix) {
    if (s.size() < prefix.size()) return false;
    return _wcsnicmp(s.c_str(), prefix.c_str(), prefix.size()) == 0;
}

static std::wstring GetEnvVar(const wchar_t* name) {
    DWORD n = GetEnvironmentVariableW(name, nullptr, 0);
    if (n == 0) return L"";
    std::wstring val(n, L'\0');
    DWORD got = GetEnvironmentVariableW(name, val.data(), n);
    if (got == 0) return L"";
    val.resize(got);
    return val;
}

static std::wstring ShortDisplayPath(const std::wstring& full) {
    std::wstring dir = GetDirectoryName(full);
    std::wstring name = GetFileNamePart(full);
    std::wstring parent = GetFileNamePart(TrimTrailingSlash(dir));
    if (!parent.empty() && !name.empty()) {
        return parent + L"\\" + name;
    }
    return full;
}

static std::wstring DefaultInstallDir() {
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\yuSnip", 0, KEY_READ, &hKey) == ERROR_SUCCESS) {
        wchar_t val[MAX_PATH * 2] = {};
        DWORD type = 0;
        DWORD cb = sizeof(val) - sizeof(wchar_t);
        LONG rc = RegQueryValueExW(hKey, L"InstallDir", nullptr, &type, reinterpret_cast<LPBYTE>(val), &cb);
        RegCloseKey(hKey);
        if (rc == ERROR_SUCCESS && (type == REG_SZ || type == REG_EXPAND_SZ) && val[0] != L'\0') {
            return TrimTrailingSlash(val);
        }
    }
    wchar_t buf[MAX_PATH] = {};
    if (SUCCEEDED(SHGetFolderPathW(nullptr, CSIDL_LOCAL_APPDATA, nullptr, SHGFP_TYPE_CURRENT, buf))) {
        return std::wstring(buf) + L"\\yuSnip";
    }
    std::wstring local = GetEnvVar(L"LOCALAPPDATA");
    if (!local.empty()) return local + L"\\yuSnip";
    return L"C:\\yuSnip";
}

static std::wstring TempDir() {
    wchar_t buf[MAX_PATH] = {};
    DWORD n = GetTempPathW(MAX_PATH, buf);
    if (n > 0 && n < MAX_PATH) return std::wstring(buf, n);
    return L"C:\\Windows\\Temp\\";
}

static bool DirectoryRequiresElevation(const std::wstring& rawDir) {
    std::wstring dir = TrimTrailingSlash(rawDir);
    if (dir.empty()) return false;

    const wchar_t* protectedVars[] = { L"ProgramFiles", L"ProgramFiles(x86)", L"SystemRoot", L"ProgramW6432" };
    for (const wchar_t* var : protectedVars) {
        std::wstring base = TrimTrailingSlash(GetEnvVar(var));
        if (!base.empty() && StartsWithInsensitive(dir, base)) {
            if (dir.size() == base.size() || dir[base.size()] == L'\\' || dir[base.size()] == L'/') {
                return true;
            }
        }
    }

    // Walk up to nearest existing directory and test file creation
    std::wstring probe = dir;
    while (!probe.empty()) {
        DWORD attrs = GetFileAttributesW(probe.c_str());
        if (attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY)) {
            break;
        }
        std::wstring parent = GetDirectoryName(probe);
        if (parent == probe || parent.empty()) break;
        probe = parent;
    }
    if (probe.empty()) return false;

    wchar_t tmpFile[MAX_PATH] = {};
    std::wstring prefix = L"ys_";
    if (GetTempFileNameW(probe.c_str(), prefix.c_str(), 0, tmpFile) != 0) {
        DeleteFileW(tmpFile);
        return false;
    }
    DWORD err = GetLastError();
    return err == ERROR_ACCESS_DENIED || err == ERROR_PRIVILEGE_NOT_HELD;
}

static bool DetectSystemLightTheme() {
    DWORD val = 1;
    DWORD size = sizeof(val);
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER,
            L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
            0, KEY_READ, &hKey) == ERROR_SUCCESS) {
        RegQueryValueExW(hKey, L"AppsUseLightTheme", nullptr, nullptr,
            reinterpret_cast<LPBYTE>(&val), &size);
        RegCloseKey(hKey);
    }
    return val != 0;
}

static bool FileExists(const std::wstring& path) {
    DWORD attrs = GetFileAttributesW(path.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && !(attrs & FILE_ATTRIBUTE_DIRECTORY);
}

static bool HasFlag(const std::wstring& rawCmd, const wchar_t* flag) {
    std::wstring lower = ToLowerCopy(rawCmd);
    std::wstring f = ToLowerCopy(flag);
    size_t pos = 0;
    while ((pos = lower.find(f, pos)) != std::wstring::npos) {
        bool leftOk = (pos == 0) || iswspace(lower[pos - 1]) || lower[pos - 1] == L'"';
        size_t end = pos + f.size();
        bool rightOk = (end == lower.size()) || iswspace(lower[end]) || lower[end] == L'"' || lower[end] == L'=';
        if (leftOk && rightOk) return true;
        pos += f.size();
    }
    return false;
}

static std::wstring ExtractFlagValue(const std::wstring& rawCmd, const wchar_t* prefix) {
    std::wstring lower = ToLowerCopy(rawCmd);
    std::wstring p = ToLowerCopy(prefix);
    size_t pos = 0;
    while ((pos = lower.find(p, pos)) != std::wstring::npos) {
        bool leftOk = (pos == 0) || iswspace(lower[pos - 1]) || lower[pos - 1] == L'"';
        if (leftOk) {
            size_t valStart = pos + p.size();
            if (valStart >= rawCmd.size()) return L"";
            if (rawCmd[valStart] == L'"') {
                size_t endQuote = rawCmd.find(L'"', valStart + 1);
                if (endQuote == std::wstring::npos) return rawCmd.substr(valStart + 1);
                return rawCmd.substr(valStart + 1, endQuote - valStart - 1);
            }
            size_t end = valStart;
            while (end < rawCmd.size() && !iswspace(rawCmd[end])) ++end;
            return rawCmd.substr(valStart, end - valStart);
        }
        pos += p.size();
    }
    return L"";
}

static bool IsProcessElevated() {
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    TOKEN_ELEVATION elev{};
    DWORD retLen = 0;
    bool elevated = GetTokenInformation(token, TokenElevation, &elev, sizeof(elev), &retLen) && elev.TokenIsElevated != 0;
    CloseHandle(token);
    return elevated;
}

static std::wstring ExtractCmdArgsTail(const wchar_t* fullCmdLine) {
    if (!fullCmdLine) return L"";
    const wchar_t* p = fullCmdLine;
    while (*p && iswspace(*p)) ++p;
    if (*p == L'"') {
        ++p;
        while (*p && *p != L'"') ++p;
        if (*p == L'"') ++p;
    } else {
        while (*p && !iswspace(*p)) ++p;
    }
    while (*p && iswspace(*p)) ++p;
    return std::wstring(p);
}

// ---------------------------------------------------------------------------
// PE-Overlay Payload Extraction
// ---------------------------------------------------------------------------
static bool TryReadPeSecurityTableOffset(HANDLE hFile, uint64_t fileSize, uint64_t& outCertOffset, uint32_t& outCertSize) {
    outCertOffset = 0;
    outCertSize = 0;
    if (fileSize < sizeof(IMAGE_DOS_HEADER)) return false;

    LARGE_INTEGER pos{};
    DWORD read = 0;
    IMAGE_DOS_HEADER dos{};
    if (!SetFilePointerEx(hFile, pos, nullptr, FILE_BEGIN) ||
        !ReadFile(hFile, &dos, sizeof(dos), &read, nullptr) ||
        read != sizeof(dos) ||
        dos.e_magic != IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew <= 0 ||
        static_cast<uint64_t>(dos.e_lfanew) > fileSize) {
        return false;
    }

    uint64_t ntOff = static_cast<uint64_t>(dos.e_lfanew);
    if (fileSize - ntOff < sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER) + sizeof(WORD)) return false;

    pos.QuadPart = static_cast<LONGLONG>(ntOff);
    DWORD peSig = 0;
    IMAGE_FILE_HEADER fileHdr{};
    WORD optMagic = 0;
    if (!SetFilePointerEx(hFile, pos, nullptr, FILE_BEGIN) ||
        !ReadFile(hFile, &peSig, sizeof(peSig), &read, nullptr) || read != sizeof(peSig) ||
        peSig != IMAGE_NT_SIGNATURE ||
        !ReadFile(hFile, &fileHdr, sizeof(fileHdr), &read, nullptr) || read != sizeof(fileHdr) ||
        !ReadFile(hFile, &optMagic, sizeof(optMagic), &read, nullptr) || read != sizeof(optMagic)) {
        return false;
    }

    IMAGE_DATA_DIRECTORY secDir{};
    pos.QuadPart = static_cast<LONGLONG>(ntOff + sizeof(DWORD) + sizeof(IMAGE_FILE_HEADER));
    if (!SetFilePointerEx(hFile, pos, nullptr, FILE_BEGIN)) return false;

    if (optMagic == IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        IMAGE_OPTIONAL_HEADER64 opt{};
        if (fileHdr.SizeOfOptionalHeader < offsetof(IMAGE_OPTIONAL_HEADER64, DataDirectory) + (IMAGE_DIRECTORY_ENTRY_SECURITY + 1) * sizeof(IMAGE_DATA_DIRECTORY))
            return false;
        if (fileSize - static_cast<uint64_t>(pos.QuadPart) < sizeof(opt)) return false;
        if (!ReadFile(hFile, &opt, sizeof(opt), &read, nullptr) || read != sizeof(opt)) return false;
        if (opt.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_SECURITY) return false;
        secDir = opt.DataDirectory[IMAGE_DIRECTORY_ENTRY_SECURITY];
    } else if (optMagic == IMAGE_NT_OPTIONAL_HDR32_MAGIC) {
        IMAGE_OPTIONAL_HEADER32 opt{};
        if (fileHdr.SizeOfOptionalHeader < offsetof(IMAGE_OPTIONAL_HEADER32, DataDirectory) + (IMAGE_DIRECTORY_ENTRY_SECURITY + 1) * sizeof(IMAGE_DATA_DIRECTORY))
            return false;
        if (fileSize - static_cast<uint64_t>(pos.QuadPart) < sizeof(opt)) return false;
        if (!ReadFile(hFile, &opt, sizeof(opt), &read, nullptr) || read != sizeof(opt)) return false;
        if (opt.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_SECURITY) return false;
        secDir = opt.DataDirectory[IMAGE_DIRECTORY_ENTRY_SECURITY];
    } else {
        return false;
    }

    if (secDir.VirtualAddress == 0 || secDir.Size == 0) return false;
    if (static_cast<uint64_t>(secDir.VirtualAddress) > fileSize) return false;
    if (static_cast<uint64_t>(secDir.Size) > fileSize - static_cast<uint64_t>(secDir.VirtualAddress)) return false;

    outCertOffset = static_cast<uint64_t>(secDir.VirtualAddress);
    outCertSize = secDir.Size;
    return true;
}

static bool TryReadPayloadFooterEndingAt(HANDLE hFile, uint64_t endPos, PayloadFooter& outFooter) {
    if (endPos < sizeof(PayloadFooter)) return false;
    LARGE_INTEGER seekPos{};
    seekPos.QuadPart = static_cast<LONGLONG>(endPos - sizeof(PayloadFooter));
    PayloadFooter footer{};
    DWORD read = 0;
    bool ok = SetFilePointerEx(hFile, seekPos, nullptr, FILE_BEGIN) &&
              ReadFile(hFile, &footer, sizeof(footer), &read, nullptr) &&
              read == sizeof(footer) &&
              memcmp(footer.magic, PAYLOAD_MAGIC, 8) == 0 &&
              footer.length > 0 &&
              footer.offset <= endPos - sizeof(PayloadFooter) &&
              footer.length <= endPos - footer.offset - sizeof(PayloadFooter) &&
              footer.offset + footer.length + sizeof(PayloadFooter) == endPos;
    if (ok) outFooter = footer;
    return ok;
}

static bool HasValidPayload(const std::wstring& selfPath, PayloadFooter* outFooter = nullptr) {
    HANDLE hFile = CreateFileW(selfPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hFile == INVALID_HANDLE_VALUE) return false;

    LARGE_INTEGER fileSize{};
    if (!GetFileSizeEx(hFile, &fileSize) || fileSize.QuadPart < static_cast<LONGLONG>(sizeof(PayloadFooter))) {
        CloseHandle(hFile);
        return false;
    }

    const uint64_t totalSize = static_cast<uint64_t>(fileSize.QuadPart);
    PayloadFooter footer{};
    bool ok = TryReadPayloadFooterEndingAt(hFile, totalSize, footer);

    // Authenticode 签名后，signtool 会将文件末尾补齐到 8 字节并追加证书表（DataDirectory[SECURITY]）。
    if (!ok) {
        uint64_t certOffset = 0;
        uint32_t certSize = 0;
        if (TryReadPeSecurityTableOffset(hFile, totalSize, certOffset, certSize)) {
            for (uint64_t pad = 0; pad <= 7; ++pad) {
                if (certOffset < pad + sizeof(PayloadFooter)) break;
                if (TryReadPayloadFooterEndingAt(hFile, certOffset - pad, footer)) {
                    ok = true;
                    break;
                }
            }
        }
    }

    CloseHandle(hFile);
    if (ok && outFooter) *outFooter = footer;
    return ok;
}

static bool ExtractPayloadToFile(const std::wstring& selfPath, const std::wstring& outPath, std::wstring& errMsg) {
    PayloadFooter footer{};
    if (!HasValidPayload(selfPath, &footer)) {
        errMsg = L"安装包数据缺失或已损坏";
        return false;
    }

    HANDLE hIn = CreateFileW(selfPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (hIn == INVALID_HANDLE_VALUE) {
        errMsg = L"无法读取安装包文件";
        return false;
    }

    HANDLE hOut = CreateFileW(outPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hOut == INVALID_HANDLE_VALUE) {
        CloseHandle(hIn);
        errMsg = L"无法写入临时安装目录";
        return false;
    }

    LARGE_INTEGER pos{};
    pos.QuadPart = static_cast<LONGLONG>(footer.offset);
    if (!SetFilePointerEx(hIn, pos, nullptr, FILE_BEGIN)) {
        CloseHandle(hOut);
        CloseHandle(hIn);
        DeleteFileW(outPath.c_str());
        errMsg = L"定位安装载荷失败";
        return false;
    }

    constexpr size_t CHUNK = 1024 * 1024;
    std::vector<uint8_t> buf(CHUNK);
    uint64_t remaining = footer.length;
    bool ok = true;

    while (remaining > 0) {
        DWORD toRead = static_cast<DWORD>(std::min<uint64_t>(CHUNK, remaining));
        DWORD got = 0;
        if (!ReadFile(hIn, buf.data(), toRead, &got, nullptr) || got == 0) {
            ok = false;
            errMsg = L"读取安装载荷失败";
            break;
        }
        DWORD written = 0;
        if (!WriteFile(hOut, buf.data(), got, &written, nullptr) || written != got) {
            ok = false;
            errMsg = L"写入临时引擎失败，请检查磁盘空间";
            break;
        }
        remaining -= got;
    }

    CloseHandle(hOut);
    CloseHandle(hIn);
    if (!ok) DeleteFileW(outPath.c_str());
    return ok;
}

static std::wstring MakeUniqueTempFile(const wchar_t* stem, const wchar_t* ext) {
    wchar_t buf[MAX_PATH] = {};
    swprintf_s(buf, L"%s%s-%lu-%llu%s",
        TempDir().c_str(), stem, GetCurrentProcessId(), GetTickCount64(), ext);
    return std::wstring(buf);
}

static void ScheduleDeleteSelf(const std::wstring& oldSelfPath);

enum class RunningCoreState {
    None,
    ClosableAtCurrentLevel,
    RequiresElevation
};

static bool TrySendIpcShutdown() {
    static constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\yuSnip_IPC_Pipe";
    static constexpr char kCmd[] = "__yusnip_shutdown__";
    HANDLE hPipe = CreateFileW(kPipeName, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
        SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (hPipe == INVALID_HANDLE_VALUE && GetLastError() == ERROR_PIPE_BUSY) {
        if (WaitNamedPipeW(kPipeName, 150)) {
            hPipe = CreateFileW(kPipeName, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        }
    }
    if (hPipe == INVALID_HANDLE_VALUE || hPipe == nullptr) return false;
    DWORD written = 0;
    bool ok = WriteFile(hPipe, kCmd, static_cast<DWORD>(sizeof(kCmd) - 1), &written, nullptr) &&
              written == static_cast<DWORD>(sizeof(kCmd) - 1);
    CloseHandle(hPipe);
    return ok;
}

static RunningCoreState CheckAndCloseRunningCore(bool allowTerminate) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return RunningCoreState::None;

    PROCESSENTRY32W pe{};
    pe.dwSize = sizeof(pe);
    std::vector<DWORD> pids;
    if (Process32FirstW(snap, &pe)) {
        do {
            if (_wcsicmp(pe.szExeFile, L"yuSnip.Core.exe") == 0) {
                pids.push_back(pe.th32ProcessID);
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);

    if (pids.empty()) return RunningCoreState::None;

    bool sawAccessDenied = false;
    for (DWORD pid : pids) {
        HANDLE h = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, pid);
        if (h) {
            if (allowTerminate) {
                TerminateProcess(h, 0);
                WaitForSingleObject(h, 2500);
            }
            CloseHandle(h);
        } else if (GetLastError() == ERROR_ACCESS_DENIED) {
            sawAccessDenied = true;
        }
    }

    if (sawAccessDenied) return RunningCoreState::RequiresElevation;
    if (allowTerminate) {
        Sleep(200);
        if (CheckAndCloseRunningCore(false) == RunningCoreState::None) {
            return RunningCoreState::None;
        }
    }
    return RunningCoreState::ClosableAtCurrentLevel;
}

static void EnsureRunningCoreClosedOrNeedElevation(bool& outNeedElevate) {
    outNeedElevate = false;
    if (CheckAndCloseRunningCore(false) == RunningCoreState::None) return;

    TrySendIpcShutdown();
    for (int i = 0; i < 18; ++i) {
        Sleep(100);
        if (CheckAndCloseRunningCore(false) == RunningCoreState::None) return;
    }

    RunningCoreState st = CheckAndCloseRunningCore(true);
    if (st == RunningCoreState::RequiresElevation && !IsProcessElevated()) {
        outNeedElevate = true;
    }
}

static int RunSilentPassthrough(const std::wstring& selfPath, const std::wstring& argsTail) {
    std::wstring enginePath = MakeUniqueTempFile(L"yusnip-engine", L".exe");
    std::wstring err;
    if (!ExtractPayloadToFile(selfPath, enginePath, err)) {
        return 1;
    }

    std::wstring dirArg = ExtractFlagValue(argsTail, L"/DIR=");
    bool needDirAdmin = !dirArg.empty() && DirectoryRequiresElevation(dirArg) && !IsProcessElevated();

    // Wait briefly for in-app update parent to finish exiting; fall back to IPC/terminate/elevation
    bool needCoreElevate = false;
    if (CheckAndCloseRunningCore(false) != RunningCoreState::None) {
        for (int i = 0; i < 30; ++i) {
            Sleep(100);
            if (CheckAndCloseRunningCore(false) == RunningCoreState::None) break;
        }
        EnsureRunningCoreClosedOrNeedElevation(needCoreElevate);
    }

    bool elevate = needDirAdmin || needCoreElevate;
    std::wstring forwardArgs = argsTail;
    if (needCoreElevate && !needDirAdmin &&
        !HasFlag(forwardArgs, L"/CURRENTUSER") && !HasFlag(forwardArgs, L"/ALLUSERS")) {
        if (!forwardArgs.empty()) forwardArgs += L" ";
        forwardArgs += L"/CURRENTUSER";
    }

    DWORD exitCode = 1;
    if (elevate) {
        SHELLEXECUTEINFOW sei{};
        sei.cbSize = sizeof(sei);
        sei.fMask = SEE_MASK_NOCLOSEPROCESS;
        sei.lpVerb = L"runas";
        sei.lpFile = enginePath.c_str();
        sei.lpParameters = forwardArgs.c_str();
        sei.nShow = SW_HIDE;
        if (ShellExecuteExW(&sei) && sei.hProcess) {
            WaitForSingleObject(sei.hProcess, INFINITE);
            GetExitCodeProcess(sei.hProcess, &exitCode);
            CloseHandle(sei.hProcess);
        } else {
            DWORD e = GetLastError();
            if (e != 0) exitCode = e;
        }
    } else {
        std::wstring cmdLine = L"\"" + enginePath + L"\"";
        if (!forwardArgs.empty()) {
            cmdLine += L" " + forwardArgs;
        }
        std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
        mutableCmd.push_back(L'\0');

        STARTUPINFOW si{};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi{};

        if (CreateProcessW(enginePath.c_str(), mutableCmd.data(), nullptr, nullptr, FALSE,
                CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
            WaitForSingleObject(pi.hProcess, INFINITE);
            GetExitCodeProcess(pi.hProcess, &exitCode);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        } else {
            SHELLEXECUTEINFOW sei{};
            sei.cbSize = sizeof(sei);
            sei.fMask = SEE_MASK_NOCLOSEPROCESS;
            sei.lpFile = enginePath.c_str();
            sei.lpParameters = forwardArgs.c_str();
            sei.nShow = SW_HIDE;
            if (ShellExecuteExW(&sei) && sei.hProcess) {
                WaitForSingleObject(sei.hProcess, INFINITE);
                GetExitCodeProcess(sei.hProcess, &exitCode);
                CloseHandle(sei.hProcess);
            }
        }
    }

    // Best-effort cleanup of temp engine (retry briefly in case antivirus still scans)
    for (int i = 0; i < 10; ++i) {
        if (DeleteFileW(enginePath.c_str()) || GetLastError() == ERROR_FILE_NOT_FOUND) break;
        Sleep(100);
    }

    // Clean up temporary in-app update installer without spawning cmd.exe (avoids console flash).
    // Note: yuSnip.Core.exe automatically sweeps %TEMP%\yusnip_update_*.exe on startup;
    // MoveFileExW reboot deletion is only a silent fallback if the app is never relaunched.
    if (exitCode == 0) {
        std::wstring tmpDir = TempDir();
        std::wstring selfDir = GetDirectoryName(selfPath);
        std::wstring selfName = GetFileNamePart(selfPath);
        if (PathsEqualInsensitive(selfDir, tmpDir) && StartsWithInsensitive(selfName, L"yusnip_update_")) {
            MoveFileExW(selfPath.c_str(), nullptr, MOVEFILE_DELAY_UNTIL_REBOOT);
        }
    }
    return static_cast<int>(exitCode);
}

// ---------------------------------------------------------------------------
// Legacy Migration Cleanup (Scheme A)
// ---------------------------------------------------------------------------
static void UpdateStartupRunKeyIfLegacy(const std::wstring& origSelfPath, const std::wstring& newLauncherPath) {
    if (origSelfPath.empty() || newLauncherPath.empty()) return;
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER,
            L"Software\\Microsoft\\Windows\\CurrentVersion\\Run",
            0, KEY_READ | KEY_WRITE, &hKey) != ERROR_SUCCESS) {
        return;
    }

    std::wstring needleLower = ToLowerCopy(origSelfPath);
    std::vector<std::wstring> toDelete;

    DWORD idx = 0;
    for (;;) {
        wchar_t nameBuf[512] = {};
        DWORD nameLen = 512;
        DWORD type = 0;
        wchar_t valBuf[2048] = {};
        DWORD valBytes = sizeof(valBuf) - sizeof(wchar_t);
        LONG rc = RegEnumValueW(hKey, idx++, nameBuf, &nameLen, nullptr, &type,
            reinterpret_cast<LPBYTE>(valBuf), &valBytes);
        if (rc == ERROR_NO_MORE_ITEMS) break;
        if (rc != ERROR_SUCCESS) continue;
        if (type != REG_SZ && type != REG_EXPAND_SZ) continue;

        std::wstring name(nameBuf, nameLen);
        std::wstring dataLower = ToLowerCopy(valBuf);
        if (dataLower.find(needleLower) != std::wstring::npos) {
            toDelete.push_back(name);
        }
    }

    if (!toDelete.empty()) {
        for (const auto& name : toDelete) {
            RegDeleteValueW(hKey, name.c_str());
        }
        std::wstring replacement = L"\"" + newLauncherPath + L"\"";
        RegSetValueExW(hKey, L"yuSnip", 0, REG_SZ,
            reinterpret_cast<const BYTE*>(replacement.c_str()),
            static_cast<DWORD>((replacement.size() + 1) * sizeof(wchar_t)));
    }
    RegCloseKey(hKey);
}

static void ScheduleDeleteSelf(const std::wstring& oldSelfPath) {
    // Do NOT combine DETACHED_PROCESS with CREATE_NO_WINDOW: on Windows, DETACHED_PROCESS
    // overrides CREATE_NO_WINDOW and causes cmd.exe to flash a visible console window.
    std::wstring cmd = L"cmd.exe /d /c ping -n 2 127.0.0.1 >nul & del /f /q \"" + oldSelfPath + L"\"";
    std::vector<wchar_t> mutableCmd(cmd.begin(), cmd.end());
    mutableCmd.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    PROCESS_INFORMATION pi{};
    if (CreateProcessW(nullptr, mutableCmd.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
}

// ---------------------------------------------------------------------------
// Direct2D Geometry Builders (G2 Continuous Corners + brand.svg Glyph)
// ---------------------------------------------------------------------------
static float Ratio(float len, float sum) {
    return sum > 0.0f ? len / sum : 1.0f;
}

static void WriteG2Corner(ID2D1GeometrySink* sink, D2D1_POINT_2F start, D2D1_POINT_2F along, D2D1_POINT_2F inward, float r) {
    if (r <= 0.0f) return;
    auto P = [&](float x, float y) -> D2D1_POINT_2F {
        return D2D1::Point2F(
            start.x + along.x * (x * r) + inward.x * (y * r),
            start.y + along.y * (x * r) + inward.y * (y * r)
        );
    };
    sink->AddBezier(D2D1::BezierSegment(P(0.3f, 0.0f), P(0.6f, 0.0f), P(0.8f, 0.2f)));
    sink->AddBezier(D2D1::BezierSegment(P(1.0f, 0.4f), P(1.0f, 0.7f), P(1.0f, 1.0f)));
}

static ID2D1PathGeometry* CreateG2RectGeometry(ID2D1Factory* factory, D2D1_RECT_F rect,
    float tl, float tr, float br, float bl) {
    float w = rect.right - rect.left;
    float h = rect.bottom - rect.top;
    if (w <= 0.0f || h <= 0.0f) return nullptr;

    tl = std::max(0.0f, tl);
    tr = std::max(0.0f, tr);
    br = std::max(0.0f, br);
    bl = std::max(0.0f, bl);

    float scale = std::min(1.0f, std::min(
        std::min(Ratio(w, tl + tr), Ratio(w, bl + br)),
        std::min(Ratio(h, tl + bl), Ratio(h, tr + br))));
    tl *= scale; tr *= scale; br *= scale; bl *= scale;

    float l = rect.left, t = rect.top, r = rect.right, b = rect.bottom;

    ID2D1PathGeometry* geom = nullptr;
    if (FAILED(factory->CreatePathGeometry(&geom))) return nullptr;
    ID2D1GeometrySink* sink = nullptr;
    if (FAILED(geom->Open(&sink))) {
        geom->Release();
        return nullptr;
    }

    sink->BeginFigure(D2D1::Point2F(l + tl, t), D2D1_FIGURE_BEGIN_FILLED);
    sink->AddLine(D2D1::Point2F(r - tr, t));
    WriteG2Corner(sink, D2D1::Point2F(r - tr, t), D2D1::Point2F(1, 0), D2D1::Point2F(0, 1), tr);
    sink->AddLine(D2D1::Point2F(r, b - br));
    WriteG2Corner(sink, D2D1::Point2F(r, b - br), D2D1::Point2F(0, 1), D2D1::Point2F(-1, 0), br);
    sink->AddLine(D2D1::Point2F(l + bl, b));
    WriteG2Corner(sink, D2D1::Point2F(l + bl, b), D2D1::Point2F(-1, 0), D2D1::Point2F(0, -1), bl);
    sink->AddLine(D2D1::Point2F(l, t + tl));
    WriteG2Corner(sink, D2D1::Point2F(l, t + tl), D2D1::Point2F(0, -1), D2D1::Point2F(1, 0), tl);
    sink->EndFigure(D2D1_FIGURE_END_CLOSED);
    sink->Close();
    sink->Release();
    return geom;
}

static ID2D1PathGeometry* CreateG2Uniform(ID2D1Factory* factory, D2D1_RECT_F rect, float radius) {
    return CreateG2RectGeometry(factory, rect, radius, radius, radius, radius);
}

static ID2D1PathGeometry* CreateBrandGlyphGeometry(ID2D1Factory* factory) {
    ID2D1PathGeometry* geom = nullptr;
    if (FAILED(factory->CreatePathGeometry(&geom))) return nullptr;
    ID2D1GeometrySink* sink = nullptr;
    if (FAILED(geom->Open(&sink))) {
        geom->Release();
        return nullptr;
    }

    sink->SetFillMode(D2D1_FILL_MODE_WINDING);
    sink->BeginFigure(D2D1::Point2F(BRAND_START_X, BRAND_START_Y), D2D1_FIGURE_BEGIN_FILLED);
    for (int i = 0; i < BRAND_CUBIC_COUNT; ++i) {
        const auto& c = BRAND_CUBICS[i];
        sink->AddBezier(D2D1::BezierSegment(
            D2D1::Point2F(c[0], c[1]),
            D2D1::Point2F(c[2], c[3]),
            D2D1::Point2F(c[4], c[5])
        ));
    }
    sink->EndFigure(D2D1_FIGURE_END_CLOSED);
    sink->Close();
    sink->Release();
    return geom;
}

static bool PtInRectF(float x, float y, D2D1_RECT_F r) {
    return x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
}

static D2D1_RECT_F DeflateRectF(D2D1_RECT_F r, float d) {
    return D2D1::RectF(r.left + d, r.top + d, r.right - d, r.bottom - d);
}

// ---------------------------------------------------------------------------
// Application State
// ---------------------------------------------------------------------------
struct ProgressSnapshot {
    int percent = 0;
    int activeFileIdx = 0;
    std::wstring phase;
};

struct App {
    HWND hwnd = nullptr;
    HINSTANCE hInst = nullptr;
    float dpiScale = 1.0f;

    // Backbuffer DIB for UpdateLayeredWindow
    HDC memDC = nullptr;
    HBITMAP dib = nullptr;
    HBITMAP oldBmp = nullptr;
    int bmpW = 0;
    int bmpH = 0;

    // Direct2D / DirectWrite resources
    ID2D1Factory* d2dFactory = nullptr;
    IDWriteFactory* dwriteFactory = nullptr;
    ID2D1DCRenderTarget* rt = nullptr;
    ID2D1SolidColorBrush* brush = nullptr;
    ID2D1PathGeometry* brandGlyph = nullptr;
    ID2D1PathGeometry* winClipGeom = nullptr;
    ID2D1PathGeometry* winBorderGeom = nullptr;
    ID2D1PathGeometry* stageClipGeom = nullptr;

    // Text formats
    IDWriteTextFormat* tfKicker = nullptr;
    IDWriteTextFormat* tfPosterTitle = nullptr;
    IDWriteTextFormat* tfPosterSub = nullptr;
    IDWriteTextFormat* tfStageFoot = nullptr;
    IDWriteTextFormat* tfPaneTitle = nullptr;
    IDWriteTextFormat* tfLead = nullptr;
    IDWriteTextFormat* tfLabel = nullptr;
    IDWriteTextFormat* tfMetaMono = nullptr;
    IDWriteTextFormat* tfPathMono = nullptr;
    IDWriteTextFormat* tfBtnChange = nullptr;
    IDWriteTextFormat* tfHint = nullptr;
    IDWriteTextFormat* tfToggleTitle = nullptr;
    IDWriteTextFormat* tfToggleSub = nullptr;
    IDWriteTextFormat* tfFooter = nullptr;
    IDWriteTextFormat* tfPrimary = nullptr;
    IDWriteTextFormat* tfSecondary = nullptr;
    IDWriteTextFormat* tfKvKey = nullptr;
    IDWriteTextFormat* tfKvVal = nullptr;
    IDWriteTextFormat* tfPct = nullptr;
    IDWriteTextFormat* tfPctSign = nullptr;
    IDWriteTextFormat* tfPhase = nullptr;
    IDWriteTextFormat* tfStreamFile = nullptr;
    IDWriteTextFormat* tfStreamStatus = nullptr;
    IDWriteTextFormat* tfDoneTitle = nullptr;
    IDWriteTextFormat* tfDoneCopy = nullptr;
    IDWriteTextFormat* tfDonePath = nullptr;
    IDWriteTextFormat* tfLink = nullptr;

    // State
    bool isDark = false;
    ColorTheme theme = MakeLightTheme();
    ViewState view = ViewState::Initial;
    bool isMigrate = false;
    bool isPreviewMigrate = false;
    bool isPreviewOnly = false;
    bool launchOnExit = false;
    bool installRunning = false;
    bool engineCleanupScheduled = false;

    std::wstring selfPath;
    std::wstring origSelfPath;
    std::wstring installDir;
    bool dirRequiresAdmin = false;
    bool optDesktop = true;
    bool optPath = true;
    bool optAutostart = false;

    // Progress
    int progressPct = 0;
    float displayPct = 0.0f;
    int activeFileIdx = 0;
    std::wstring phaseText = L"准备目录";
    std::wstring lastErrorText;
    std::wstring lastLogPath;

    // Animation state (0..1)
    float toggleAnim[3] = { 1.0f, 1.0f, 0.0f };
    bool animTimerActive = false;

    // Interaction state
    HitId hoverId = HitId::None;
    HitId pressedId = HitId::None;
    bool trackingMouse = false;

    // Worker thread
    std::thread worker;
    std::atomic<bool> cancelRequested{ false };

    ~App() {
        if (worker.joinable()) worker.join();
        ReleaseD2D();
        DestroyDIB();
    }

    void DestroyDIB() {
        if (memDC) {
            if (oldBmp) { SelectObject(memDC, oldBmp); oldBmp = nullptr; }
            if (dib) { DeleteObject(dib); dib = nullptr; }
            DeleteDC(memDC);
            memDC = nullptr;
        }
        bmpW = bmpH = 0;
    }

    bool EnsureDIB(int w, int h) {
        if (memDC && dib && bmpW == w && bmpH == h) return true;
        DestroyDIB();

        HDC screenDC = GetDC(nullptr);
        memDC = CreateCompatibleDC(screenDC);
        ReleaseDC(nullptr, screenDC);
        if (!memDC) return false;

        BITMAPINFO bmi{};
        bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h; // top-down
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = BI_RGB;

        void* bits = nullptr;
        dib = CreateDIBSection(memDC, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
        if (!dib) {
            DestroyDIB();
            return false;
        }
        oldBmp = static_cast<HBITMAP>(SelectObject(memDC, dib));
        bmpW = w;
        bmpH = h;
        return true;
    }

    void ReleaseTextFormats() {
        IDWriteTextFormat** all[] = {
            &tfKicker, &tfPosterTitle, &tfPosterSub, &tfStageFoot,
            &tfPaneTitle, &tfLead, &tfLabel, &tfMetaMono, &tfPathMono,
            &tfBtnChange, &tfHint, &tfToggleTitle, &tfToggleSub,
            &tfFooter, &tfPrimary, &tfSecondary, &tfKvKey, &tfKvVal,
            &tfPct, &tfPctSign, &tfPhase, &tfStreamFile, &tfStreamStatus,
            &tfDoneTitle, &tfDoneCopy, &tfDonePath, &tfLink
        };
        for (auto** p : all) {
            if (*p) { (*p)->Release(); *p = nullptr; }
        }
    }

    void ReleaseD2D() {
        ReleaseTextFormats();
        if (stageClipGeom) { stageClipGeom->Release(); stageClipGeom = nullptr; }
        if (winBorderGeom) { winBorderGeom->Release(); winBorderGeom = nullptr; }
        if (winClipGeom) { winClipGeom->Release(); winClipGeom = nullptr; }
        if (brandGlyph) { brandGlyph->Release(); brandGlyph = nullptr; }
        if (brush) { brush->Release(); brush = nullptr; }
        if (rt) { rt->Release(); rt = nullptr; }
        if (dwriteFactory) { dwriteFactory->Release(); dwriteFactory = nullptr; }
        if (d2dFactory) { d2dFactory->Release(); d2dFactory = nullptr; }
    }

    IDWriteTextFormat* MakeFmt(const wchar_t* family, float size,
        DWRITE_FONT_WEIGHT weight = DWRITE_FONT_WEIGHT_NORMAL,
        DWRITE_TEXT_ALIGNMENT halign = DWRITE_TEXT_ALIGNMENT_LEADING,
        DWRITE_PARAGRAPH_ALIGNMENT valign = DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        bool wrap = false) {
        IDWriteTextFormat* fmt = nullptr;
        if (FAILED(dwriteFactory->CreateTextFormat(
                family, nullptr, weight, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                size, L"zh-CN", &fmt))) {
            return nullptr;
        }
        fmt->SetTextAlignment(halign);
        fmt->SetParagraphAlignment(valign);
        fmt->SetWordWrapping(wrap ? DWRITE_WORD_WRAPPING_WRAP : DWRITE_WORD_WRAPPING_NO_WRAP);
        if (!wrap) {
            DWRITE_TRIMMING trimming{ DWRITE_TRIMMING_GRANULARITY_CHARACTER, 0, 0 };
            IDWriteInlineObject* ellipsis = nullptr;
            if (SUCCEEDED(dwriteFactory->CreateEllipsisTrimmingSign(fmt, &ellipsis))) {
                fmt->SetTrimming(&trimming, ellipsis);
                ellipsis->Release();
            }
        }
        return fmt;
    }

    bool InitD2D() {
        if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, &d2dFactory))) return false;
        if (FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                reinterpret_cast<IUnknown**>(&dwriteFactory)))) return false;

        D2D1_RENDER_TARGET_PROPERTIES props = D2D1::RenderTargetProperties(
            D2D1_RENDER_TARGET_TYPE_DEFAULT,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
            96.0f, 96.0f,
            D2D1_RENDER_TARGET_USAGE_NONE,
            D2D1_FEATURE_LEVEL_DEFAULT
        );
        if (FAILED(d2dFactory->CreateDCRenderTarget(&props, &rt))) return false;
        rt->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        rt->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);

        if (FAILED(rt->CreateSolidColorBrush(Hex(0xFFFFFF), &brush))) return false;

        brandGlyph = CreateBrandGlyphGeometry(d2dFactory);
        winClipGeom = CreateG2Uniform(d2dFactory, D2D1::RectF(0, 0, WIN_W, WIN_H), WIN_RADIUS);
        winBorderGeom = CreateG2Uniform(d2dFactory, D2D1::RectF(0.5f, 0.5f, WIN_W - 0.5f, WIN_H - 0.5f), WIN_RADIUS - 0.5f);
        stageClipGeom = CreateG2RectGeometry(d2dFactory, D2D1::RectF(0, 0, STAGE_W, WIN_H), WIN_RADIUS, 0, 0, WIN_RADIUS);

        const wchar_t* sans = L"Microsoft YaHei UI";
        const wchar_t* mono = L"Consolas";

        tfKicker      = MakeFmt(mono, 10.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfPosterTitle = MakeFmt(sans, 30.0f, DWRITE_FONT_WEIGHT_BOLD, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR, true);
        tfPosterSub   = MakeFmt(sans, 12.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfStageFoot   = MakeFmt(mono, 11.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_FAR);

        tfPaneTitle   = MakeFmt(sans, 22.0f, DWRITE_FONT_WEIGHT_BOLD, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfLead        = MakeFmt(sans, 12.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR, true);
        tfLabel       = MakeFmt(sans, 12.0f, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfMetaMono    = MakeFmt(mono, 11.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_TRAILING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfPathMono    = MakeFmt(mono, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfBtnChange   = MakeFmt(sans, 12.0f, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfHint        = MakeFmt(sans, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);

        tfToggleTitle = MakeFmt(sans, 13.0f, DWRITE_FONT_WEIGHT_MEDIUM, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfToggleSub   = MakeFmt(sans, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);

        tfFooter      = MakeFmt(sans, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfPrimary     = MakeFmt(sans, 13.5f, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfSecondary   = MakeFmt(sans, 13.0f, DWRITE_FONT_WEIGHT_MEDIUM, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);

        tfKvKey       = MakeFmt(sans, 12.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfKvVal       = MakeFmt(mono, 12.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);

        tfPct         = MakeFmt(mono, 40.0f, DWRITE_FONT_WEIGHT_BOLD, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfPctSign     = MakeFmt(mono, 16.0f, DWRITE_FONT_WEIGHT_MEDIUM, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfPhase       = MakeFmt(sans, 12.5f, DWRITE_FONT_WEIGHT_MEDIUM, DWRITE_TEXT_ALIGNMENT_TRAILING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfStreamFile  = MakeFmt(mono, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        tfStreamStatus= MakeFmt(sans, 11.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_TRAILING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);

        tfDoneTitle   = MakeFmt(sans, 27.0f, DWRITE_FONT_WEIGHT_BOLD, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
        tfDoneCopy    = MakeFmt(sans, 13.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR, true);
        tfDonePath    = MakeFmt(mono, 11.5f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_NEAR, true);
        tfLink        = MakeFmt(sans, 12.0f, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);

        return true;
    }

    // Geometry rects for layout & hit-testing (window coordinates, 0..740 x 0..452)
    static D2D1_RECT_F MinBtnRect()   { return D2D1::RectF(WIN_W - 16 - 30 - 2 - 30, 14, WIN_W - 16 - 30 - 2, 14 + 26); }
    static D2D1_RECT_F CloseBtnRect() { return D2D1::RectF(WIN_W - 16 - 30, 14, WIN_W - 16, 14 + 26); }

    D2D1_RECT_F PathFieldRect() const {
        float top = (view == ViewState::Migrate) ? 268.0f : 128.0f;
        return D2D1::RectF(CONTENT_X, top, CONTENT_R, top + 40.0f);
    }

    D2D1_RECT_F ChangeDirRect() const {
        D2D1_RECT_F pf = PathFieldRect();
        return D2D1::RectF(pf.right - 6.0f - 52.0f, pf.top + 6.0f, pf.right - 6.0f, pf.bottom - 6.0f);
    }

    static D2D1_RECT_F ToggleRowRect(int idx) {
        float top = 208.0f + idx * 50.0f;
        return D2D1::RectF(CONTENT_X, top, CONTENT_R, top + 50.0f);
    }

    static D2D1_RECT_F PrimaryBtnRect() {
        float top = WIN_H - PANE_PAD_B - 40.0f;
        return D2D1::RectF(CONTENT_R - 128.0f, top, CONTENT_R, top + 40.0f);
    }

    static D2D1_RECT_F SecondaryCloseRect() {
        float top = WIN_H - PANE_PAD_B - 40.0f;
        float right = CONTENT_R - 128.0f - 10.0f;
        return D2D1::RectF(right - 88.0f, top, right, top + 40.0f);
    }

    static D2D1_RECT_F OpenDirLinkRect() {
        float top = WIN_H - PANE_PAD_B - 30.0f;
        return D2D1::RectF(CONTENT_X, top, CONTENT_X + 86.0f, top + 24.0f);
    }

    static D2D1_RECT_F DonePathRect() {
        return D2D1::RectF(CONTENT_X, 240.0f, CONTENT_R, 276.0f);
    }

    static D2D1_RECT_F ErrorLogLinkRect() {
        float top = WIN_H - PANE_PAD_B - 30.0f;
        return D2D1::RectF(CONTENT_X, top, CONTENT_X + 76.0f, top + 24.0f);
    }

    HitId HitTest(float wx, float wy) const {
        if (wx < 0 || wy < 0 || wx > WIN_W || wy > WIN_H) return HitId::None;
        if (PtInRectF(wx, wy, MinBtnRect())) return HitId::MinBtn;
        if (PtInRectF(wx, wy, CloseBtnRect())) return HitId::CloseBtn;

        if (view == ViewState::Initial) {
            if (PtInRectF(wx, wy, ChangeDirRect())) return HitId::ChangeDir;
            if (PtInRectF(wx, wy, ToggleRowRect(0))) return HitId::ToggleDesktop;
            if (PtInRectF(wx, wy, ToggleRowRect(1))) return HitId::TogglePath;
            if (PtInRectF(wx, wy, ToggleRowRect(2))) return HitId::ToggleAutostart;
            if (PtInRectF(wx, wy, PrimaryBtnRect())) return HitId::PrimaryAction;
        } else if (view == ViewState::Migrate) {
            if (PtInRectF(wx, wy, ChangeDirRect())) return HitId::ChangeDir;
            if (PtInRectF(wx, wy, PrimaryBtnRect())) return HitId::PrimaryAction;
        } else if (view == ViewState::Done) {
            if (PtInRectF(wx, wy, DonePathRect())) return HitId::OpenInstallDir;
            if (PtInRectF(wx, wy, OpenDirLinkRect())) return HitId::OpenInstallDir;
            if (PtInRectF(wx, wy, SecondaryCloseRect())) return HitId::SecondaryClose;
            if (PtInRectF(wx, wy, PrimaryBtnRect())) return HitId::PrimaryAction;
        } else if (view == ViewState::Error) {
            if (!lastLogPath.empty() && PtInRectF(wx, wy, ErrorLogLinkRect())) return HitId::OpenLogFile;
            if (PtInRectF(wx, wy, SecondaryCloseRect())) return HitId::ErrorBack;
            if (PtInRectF(wx, wy, PrimaryBtnRect())) return HitId::SecondaryClose;
        }

        if (wx < STAGE_W || wy < 54.0f) return HitId::DragArea;
        return HitId::None;
    }

    // Drawing helpers
    void SetColor(D2D1_COLOR_F c) { brush->SetColor(c); }

    void FillG2(D2D1_RECT_F r, float radius, D2D1_COLOR_F c) {
        if (auto* g = CreateG2Uniform(d2dFactory, r, radius)) {
            SetColor(c);
            rt->FillGeometry(g, brush);
            g->Release();
        }
    }

    void StrokeG2(D2D1_RECT_F r, float radius, D2D1_COLOR_F c, float strokeW = 1.0f) {
        D2D1_RECT_F inset = DeflateRectF(r, strokeW * 0.5f);
        if (auto* g = CreateG2Uniform(d2dFactory, inset, std::max(0.0f, radius - strokeW * 0.5f))) {
            SetColor(c);
            rt->DrawGeometry(g, brush, strokeW);
            g->Release();
        }
    }

    void DrawTextStr(const std::wstring& s, IDWriteTextFormat* fmt, D2D1_RECT_F r, D2D1_COLOR_F c,
        bool underline = false) {
        if (!fmt || s.empty()) return;
        SetColor(c);
        if (!underline) {
            rt->DrawText(s.c_str(), static_cast<UINT32>(s.size()), fmt, r, brush,
                D2D1_DRAW_TEXT_OPTIONS_CLIP);
            return;
        }
        IDWriteTextLayout* layout = nullptr;
        if (SUCCEEDED(dwriteFactory->CreateTextLayout(s.c_str(), static_cast<UINT32>(s.size()),
                fmt, std::max(1.0f, r.right - r.left), std::max(1.0f, r.bottom - r.top), &layout))) {
            DWRITE_TEXT_RANGE range{ 0, static_cast<UINT32>(s.size()) };
            layout->SetUnderline(TRUE, range);
            rt->DrawTextLayout(D2D1::Point2F(r.left, r.top), layout, brush, D2D1_DRAW_TEXT_OPTIONS_CLIP);
            layout->Release();
        }
    }

    void DrawTrackedText(const wchar_t* s, IDWriteTextFormat* fmt, D2D1_RECT_F r, float letterSpacing, D2D1_COLOR_F c) {
        if (!fmt) return;
        std::wstring ws(s);
        IDWriteTextLayout* layout = nullptr;
        if (SUCCEEDED(dwriteFactory->CreateTextLayout(ws.c_str(), static_cast<UINT32>(ws.size()),
                fmt, std::max(1.0f, r.right - r.left), std::max(1.0f, r.bottom - r.top), &layout))) {
            IDWriteTextLayout1* l1 = nullptr;
            if (SUCCEEDED(layout->QueryInterface(__uuidof(IDWriteTextLayout1), reinterpret_cast<void**>(&l1)))) {
                DWRITE_TEXT_RANGE range{ 0, static_cast<UINT32>(ws.size()) };
                l1->SetCharacterSpacing(0.0f, letterSpacing, 0.0f, range);
                l1->Release();
            }
            SetColor(c);
            rt->DrawTextLayout(D2D1::Point2F(r.left, r.top), layout, brush);
            layout->Release();
        }
    }

    void DrawBrandLogo(float x, float y, float size, D2D1_COLOR_F color, float rotDeg = 0.0f) {
        if (!brandGlyph) return;
        D2D1_MATRIX_3X2_F oldTf{};
        rt->GetTransform(&oldTf);

        float scale = size / BRAND_VIEWBOX_W;
        float cx = x + size * 0.5f;
        float cy = y + size * 0.5f;

        D2D1_MATRIX_3X2_F m =
            D2D1::Matrix3x2F::Translation(-BRAND_VIEWBOX_X - BRAND_VIEWBOX_W * 0.5f,
                                          -BRAND_VIEWBOX_Y - BRAND_VIEWBOX_H * 0.5f) *
            D2D1::Matrix3x2F::Scale(scale, scale) *
            D2D1::Matrix3x2F::Rotation(rotDeg) *
            D2D1::Matrix3x2F::Translation(cx, cy) *
            oldTf;

        rt->SetTransform(m);
        SetColor(color);
        rt->FillGeometry(brandGlyph, brush);
        rt->SetTransform(oldTf);
    }

    void DrawShadow() {
        // Multi-layer soft ambient + key shadow approximating CSS drop-shadow(0 28 60) + (0 5 16)
        constexpr int LAYERS = 14;
        for (int i = LAYERS; i >= 1; --i) {
            float t = static_cast<float>(i) / static_cast<float>(LAYERS);
            float spread = t * 18.0f;
            float offsetY = 1.5f + t * 7.5f;
            float alpha = (isDark ? 0.036f : 0.017f) * (1.0f - t * 0.65f);
            D2D1_RECT_F r = D2D1::RectF(-spread, -spread + offsetY, WIN_W + spread, WIN_H + spread + offsetY);
            FillG2(r, WIN_RADIUS + spread * 0.85f, Hex(0x120E26, alpha));
        }
        // Tight contact shadow
        FillG2(D2D1::RectF(-1.5f, 1.5f, WIN_W + 1.5f, WIN_H + 3.0f), WIN_RADIUS + 1.5f,
            Hex(0x120E26, isDark ? 0.24f : 0.06f));
    }

    void DrawLeftStage() {
        rt->PushLayer(D2D1::LayerParameters(D2D1::InfiniteRect(), stageClipGeom), nullptr);

        // Diagonal matte gradient (#161133 -> #0E0B22)
        D2D1_GRADIENT_STOP stops[2] = {
            { 0.0f, theme.stageA },
            { 1.0f, theme.stageB }
        };
        ID2D1GradientStopCollection* stopCol = nullptr;
        if (SUCCEEDED(rt->CreateGradientStopCollection(stops, 2, &stopCol))) {
            ID2D1LinearGradientBrush* lg = nullptr;
            // 166deg diagonal approximation
            if (SUCCEEDED(rt->CreateLinearGradientBrush(
                    D2D1::LinearGradientBrushProperties(
                        D2D1::Point2F(STAGE_W * 0.12f, 0.0f),
                        D2D1::Point2F(STAGE_W * 0.88f, WIN_H)),
                    stopCol, &lg))) {
                rt->FillRectangle(D2D1::RectF(0, 0, STAGE_W, WIN_H), lg);
                lg->Release();
            }
            stopCol->Release();
        }

        // Soft top-right radial glow
        D2D1_GRADIENT_STOP gstops[2] = {
            { 0.0f, theme.stageGlow },
            { 1.0f, D2D1::ColorF(theme.stageGlow.r, theme.stageGlow.g, theme.stageGlow.b, 0.0f) }
        };
        ID2D1GradientStopCollection* gcol = nullptr;
        if (SUCCEEDED(rt->CreateGradientStopCollection(gstops, 2, &gcol))) {
            ID2D1RadialGradientBrush* rg = nullptr;
            if (SUCCEEDED(rt->CreateRadialGradientBrush(
                    D2D1::RadialGradientBrushProperties(
                        D2D1::Point2F(STAGE_W * 0.84f, WIN_H * 0.16f),
                        D2D1::Point2F(0, 0), 210.0f, 195.0f),
                    gcol, &rg))) {
                rt->FillRectangle(D2D1::RectF(0, 0, STAGE_W, WIN_H), rg);
                rg->Release();
            }
            gcol->Release();
        }

        // Giant cropped -8 deg rotated watermark bottom-left (5.2% white)
        DrawBrandLogo(-58.0f, WIN_H - 266.0f + 48.0f, 266.0f, Hex(0xFFFFFF, 0.052f), -8.0f);

        // Subtle + registration crosshairs (20% white)
        auto drawCross = [&](float cx, float cy) {
            SetColor(Hex(0xFFFFFF, 0.20f));
            rt->DrawLine(D2D1::Point2F(cx - 5.5f, cy), D2D1::Point2F(cx + 5.5f, cy), brush, 1.0f);
            rt->DrawLine(D2D1::Point2F(cx, cy - 5.5f), D2D1::Point2F(cx, cy + 5.5f), brush, 1.0f);
        };
        drawCross(STAGE_W - 28.0f - 5.5f, 34.0f + 5.5f);
        drawCross(STAGE_W - 28.0f - 5.5f, WIN_H - 32.0f - 5.5f);

        // Top-left white brand logo (30x30 unclipped)
        DrawBrandLogo(28.0f, 32.0f, 30.0f, Hex(0xFFFFFF, 1.0f));

        // Center poster block
        DrawTrackedText(L"YUSNIP", tfKicker, D2D1::RectF(30.0f, 139.0f, STAGE_W - 30.0f, 156.0f),
            2.7f, Hex(0xFFFFFF, 0.44f));

        DrawTextStr(L"把想法\n留在画面上。", tfPosterTitle,
            D2D1::RectF(30.0f, 165.0f, STAGE_W - 24.0f, 256.0f), Hex(0xFFFFFF, 1.0f));

        // 28 x 1.5 horizontal rule
        SetColor(Hex(0xFFFFFF, 0.28f));
        rt->FillRectangle(D2D1::RectF(30.0f, 266.0f, 58.0f, 267.5f), brush);

        DrawTextStr(L"截图、标注、贴图与录屏", tfPosterSub,
            D2D1::RectF(30.0f, 280.0f, STAGE_W - 24.0f, 302.0f), Hex(0xFFFFFF, 0.60f));

        // Bottom-left version footer
        std::wstring verFoot = L"v";
        verFoot += YUSNIP_VERSION_STR;
        verFoot += L" · Windows x64";
        DrawTextStr(verFoot, tfStageFoot,
            D2D1::RectF(30.0f, WIN_H - 48.0f, STAGE_W - 30.0f, WIN_H - 28.0f), Hex(0xFFFFFF, 0.44f));

        rt->PopLayer();
    }

    void DrawWinControls() {
        // Minimize
        D2D1_RECT_F minR = MinBtnRect();
        bool minHover = (hoverId == HitId::MinBtn);
        if (minHover) FillG2(minR, 8.0f, theme.track);
        SetColor(minHover ? theme.ink : theme.subtle);
        float mcx = (minR.left + minR.right) * 0.5f;
        float mcy = (minR.top + minR.bottom) * 0.5f;
        rt->DrawLine(D2D1::Point2F(mcx - 4.0f, mcy), D2D1::Point2F(mcx + 4.0f, mcy), brush, 1.25f);

        // Close
        D2D1_RECT_F closeR = CloseBtnRect();
        bool closeHover = (hoverId == HitId::CloseBtn);
        bool closeDisabled = installRunning;
        if (closeHover && !closeDisabled) FillG2(closeR, 8.0f, theme.dangerHover);
        D2D1_COLOR_F cc = closeDisabled
            ? D2D1::ColorF(theme.subtle.r, theme.subtle.g, theme.subtle.b, 0.35f)
            : (closeHover ? theme.vermilion : theme.subtle);
        SetColor(cc);
        float ccx = (closeR.left + closeR.right) * 0.5f;
        float ccy = (closeR.top + closeR.bottom) * 0.5f;
        rt->DrawLine(D2D1::Point2F(ccx - 3.3f, ccy - 3.3f), D2D1::Point2F(ccx + 3.3f, ccy + 3.3f), brush, 1.25f);
        rt->DrawLine(D2D1::Point2F(ccx + 3.3f, ccy - 3.3f), D2D1::Point2F(ccx - 3.3f, ccy + 3.3f), brush, 1.25f);
    }

    void DrawPathPickerSection(float labelTop) {
        DrawTextStr(L"安装目录", tfLabel, D2D1::RectF(CONTENT_X, labelTop, CONTENT_X + 120.0f, labelTop + 18.0f), theme.ink2);
        DrawTextStr(L"约 80 MB", tfMetaMono, D2D1::RectF(CONTENT_R - 100.0f, labelTop, CONTENT_R, labelTop + 18.0f), theme.subtle);

        D2D1_RECT_F pf = PathFieldRect();
        FillG2(pf, 12.0f, theme.fieldBg);
        StrokeG2(pf, 12.0f, theme.rule, 1.0f);

        D2D1_RECT_F ch = ChangeDirRect();
        if (hoverId == HitId::ChangeDir) {
            FillG2(ch, 8.0f, theme.track);
        }

        DrawTextStr(installDir, tfPathMono,
            D2D1::RectF(pf.left + 13.0f, pf.top, ch.left - 8.0f, pf.bottom), theme.ink);
        DrawTextStr(L"更改", tfBtnChange, ch, theme.brand);

        std::wstring hint = dirRequiresAdmin
            ? L"系统受保护目录，安装时将请求管理员授权"
            : L"当前用户目录，无需管理员权限";
        DrawTextStr(hint, tfHint,
            D2D1::RectF(CONTENT_X, pf.bottom + 7.0f, CONTENT_R, pf.bottom + 26.0f),
            dirRequiresAdmin ? theme.vermilion : theme.muted);
    }

    void DrawPrimaryButton(const wchar_t* text, bool enabled = true) {
        D2D1_RECT_F r = PrimaryBtnRect();
        if (pressedId == HitId::PrimaryAction && enabled) {
            r.top += 1.0f; r.bottom += 1.0f;
        }
        D2D1_COLOR_F bg = theme.brand;
        if (pressedId == HitId::PrimaryAction && enabled) bg = theme.brandPressed;
        else if (hoverId == HitId::PrimaryAction && enabled) bg = theme.brandHover;
        if (!enabled) bg.a = 0.5f;

        FillG2(r, 12.0f, bg);
        DrawTextStr(text, tfPrimary, r, Hex(0xFFFFFF, 1.0f));
    }

    void DrawSecondaryButton(const wchar_t* text, HitId id) {
        D2D1_RECT_F r = SecondaryCloseRect();
        D2D1_COLOR_F bg = (hoverId == id) ? theme.track : theme.fieldBg;
        FillG2(r, 12.0f, bg);
        StrokeG2(r, 12.0f, theme.ruleStrong, 1.0f);
        DrawTextStr(text, tfSecondary, r, theme.ink);
    }

    void DrawToggleRow(int idx, const wchar_t* title, const wchar_t* sub, HitId id) {
        D2D1_RECT_F row = ToggleRowRect(idx);
        float t = toggleAnim[idx];

        if (idx > 0) {
            SetColor(theme.rule);
            rt->DrawLine(D2D1::Point2F(CONTENT_X, row.top), D2D1::Point2F(CONTENT_R, row.top), brush, 1.0f);
        }

        DrawTextStr(title, tfToggleTitle, D2D1::RectF(row.left, row.top + 7.0f, row.right - 52.0f, row.top + 25.0f), theme.ink);
        DrawTextStr(sub, tfToggleSub, D2D1::RectF(row.left, row.top + 26.0f, row.right - 52.0f, row.top + 43.0f), theme.subtle);

        // 34 x 20 pill switch
        float swW = 34.0f, swH = 20.0f;
        float swX = row.right - swW;
        float swY = (row.top + row.bottom - swH) * 0.5f;
        D2D1_ROUNDED_RECT trackRR = D2D1::RoundedRect(D2D1::RectF(swX, swY, swX + swW, swY + swH), 10.0f, 10.0f);
        D2D1_COLOR_F trackColor = LerpColor(theme.toggleOff, theme.brand, t);
        if (hoverId == id && t < 0.5f) {
            trackColor = LerpColor(trackColor, theme.muted, 0.14f);
        }
        SetColor(trackColor);
        rt->FillRoundedRectangle(trackRR, brush);

        // Knob 16 x 16 with tiny drop shadow
        float knobCx = swX + 10.0f + t * 14.0f;
        float knobCy = swY + 10.0f;
        SetColor(Hex(0x000000, 0.18f));
        rt->FillEllipse(D2D1::Ellipse(D2D1::Point2F(knobCx, knobCy + 0.8f), 8.0f, 8.0f), brush);
        SetColor(Hex(0xFFFFFF, 1.0f));
        rt->FillEllipse(D2D1::Ellipse(D2D1::Point2F(knobCx, knobCy), 8.0f, 8.0f), brush);
    }

    void DrawViewInitial() {
        DrawTextStr(L"安装", tfPaneTitle, D2D1::RectF(CONTENT_X, 36.0f, CONTENT_R - 64.0f, 68.0f), theme.ink);
        DrawTextStr(L"部署轻量启动壳与平铺运行库，无需额外运行环境。", tfLead,
            D2D1::RectF(CONTENT_X, 71.0f, CONTENT_R, 94.0f), theme.muted);

        DrawPathPickerSection(103.0f);

        // Hairline-bounded toggle list
        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, 208.0f), D2D1::Point2F(CONTENT_R, 208.0f), brush, 1.0f);
        DrawToggleRow(0, L"桌面快捷方式", L"在桌面创建启动入口", HitId::ToggleDesktop);
        DrawToggleRow(1, L"命令行 PATH", L"在任意终端直接调用 yusnip", HitId::TogglePath);
        DrawToggleRow(2, L"开机自动启动", L"登录系统后静默驻留托盘", HitId::ToggleAutostart);
        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, 208.0f + 150.0f), D2D1::Point2F(CONTENT_R, 208.0f + 150.0f), brush, 1.0f);

        // Footer
        D2D1_RECT_F pr = PrimaryBtnRect();
        DrawTextStr(L"卸载时可保留个人配置", tfFooter,
            D2D1::RectF(CONTENT_X, pr.top, pr.left - 14.0f, pr.bottom), theme.subtle);
        DrawPrimaryButton(L"立即安装");
    }

    void DrawViewMigrate() {
        DrawTextStr(L"升级至安装版", tfPaneTitle, D2D1::RectF(CONTENT_X, 36.0f, CONTENT_R - 64.0f, 68.0f), theme.ink);
        DrawTextStr(L"原配置、历史记录与已下载的离线模型将完整保留。", tfLead,
            D2D1::RectF(CONTENT_X, 71.0f, CONTENT_R, 94.0f), theme.muted);

        // Hairline KV list (2 rows)
        float kvTop = 114.0f;
        float rowH = 56.0f;
        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, kvTop), D2D1::Point2F(CONTENT_R, kvTop), brush, 1.0f);

        std::wstring oldDisp = ShortDisplayPath(origSelfPath);
        DrawTextStr(L"当前旧版", tfKvKey, D2D1::RectF(CONTENT_X, kvTop + 12.0f, CONTENT_X + 74.0f, kvTop + 32.0f), theme.muted);
        DrawTextStr(oldDisp, tfKvVal, D2D1::RectF(CONTENT_X + 74.0f, kvTop + 12.0f, CONTENT_R, kvTop + 30.0f), theme.ink);
        DrawTextStr(L"迁移完成后自动清理，不留残留文件", tfHint, D2D1::RectF(CONTENT_X + 74.0f, kvTop + 31.0f, CONTENT_R, kvTop + 50.0f), theme.subtle);

        float row2 = kvTop + rowH;
        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, row2), D2D1::Point2F(CONTENT_R, row2), brush, 1.0f);

        DrawTextStr(L"个人数据", tfKvKey, D2D1::RectF(CONTENT_X, row2 + 12.0f, CONTENT_X + 74.0f, row2 + 32.0f), theme.muted);
        DrawTextStr(L"AppData\\Roaming\\yuSnip", tfKvVal, D2D1::RectF(CONTENT_X + 74.0f, row2 + 12.0f, CONTENT_R, row2 + 30.0f), theme.ink);
        DrawTextStr(L"设置、贴图历史与离线模型原样保留", tfHint, D2D1::RectF(CONTENT_X + 74.0f, row2 + 31.0f, CONTENT_R, row2 + 50.0f), theme.subtle);

        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, row2 + rowH), D2D1::Point2F(CONTENT_R, row2 + rowH), brush, 1.0f);

        DrawPathPickerSection(244.0f);

        D2D1_RECT_F pr = PrimaryBtnRect();
        DrawTextStr(L"快捷方式与自启将自动更新", tfFooter,
            D2D1::RectF(CONTENT_X, pr.top, pr.left - 14.0f, pr.bottom), theme.subtle);
        DrawPrimaryButton(L"立即升级");
    }

    void DrawViewInstalling() {
        DrawTextStr(isMigrate ? L"正在迁移" : L"正在安装", tfPaneTitle,
            D2D1::RectF(CONTENT_X, 36.0f, CONTENT_R - 64.0f, 68.0f), theme.ink);

        int shownPct = std::max(0, std::min(100, static_cast<int>(std::round(displayPct))));
        std::wstring pctStr = std::to_wstring(shownPct);
        D2D1_RECT_F pctR = D2D1::RectF(CONTENT_X, 82.0f, CONTENT_X + 120.0f, 128.0f);
        DrawTextStr(pctStr, tfPct, pctR, theme.ink);

        // Measure width of pctStr so '%' sits right next to it cleanly
        float numW = 24.0f;
        IDWriteTextLayout* lay = nullptr;
        if (SUCCEEDED(dwriteFactory->CreateTextLayout(pctStr.c_str(), static_cast<UINT32>(pctStr.size()),
                tfPct, 120.0f, 46.0f, &lay))) {
            DWRITE_TEXT_METRICS tm{};
            if (SUCCEEDED(lay->GetMetrics(&tm))) numW = tm.width;
            lay->Release();
        }
        DrawTextStr(L"%", tfPctSign,
            D2D1::RectF(CONTENT_X + numW + 2.0f, 96.0f, CONTENT_X + numW + 24.0f, 126.0f), theme.muted);

        DrawTextStr(phaseText, tfPhase, D2D1::RectF(CONTENT_X + 120.0f, 96.0f, CONTENT_R, 126.0f), theme.brand);

        // 3px progress track
        float barY = 144.0f;
        SetColor(theme.track);
        rt->FillRectangle(D2D1::RectF(CONTENT_X, barY, CONTENT_R, barY + 3.0f), brush);
        float frac = std::max(0.0f, std::min(1.0f, displayPct / 100.0f));
        SetColor(theme.brand);
        rt->FillRectangle(D2D1::RectF(CONTENT_X, barY, CONTENT_X + CONTENT_W * frac, barY + 3.0f), brush);

        // 6-row file stream
        float fsTop = 171.0f;
        SetColor(theme.rule);
        rt->DrawLine(D2D1::Point2F(CONTENT_X, fsTop), D2D1::Point2F(CONTENT_R, fsTop), brush, 1.0f);

        const wchar_t* files[6] = {
            L"app\\yuSnip.Core.exe",
            L"app\\native\\libSkiaSharp.dll",
            L"app\\native\\OpenCvSharpExtern.dll",
            L"app\\native\\onnxruntime.dll",
            L"app\\native\\vcruntime140.dll",
            isMigrate ? L"yuSnip.exe · 清理旧版" : L"yuSnip.exe"
        };

        for (int i = 0; i < 6; ++i) {
            float ry = fsTop + 10.0f + i * 29.0f;
            bool isDone = (shownPct >= 100) || (i < activeFileIdx);
            bool isActive = !isDone && (i == activeFileIdx);

            D2D1_COLOR_F nameColor = isActive ? theme.ink : (isDone ? theme.muted : theme.subtle);
            D2D1_COLOR_F stColor = isActive ? theme.brand : theme.ok;
            const wchar_t* stText = isDone ? L"已完成" : (isActive ? L"写入中" : L"");

            if (isActive && tfStreamFile) tfStreamFile->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            if (isActive) {
                IDWriteTextLayout* fl = nullptr;
                std::wstring fw(files[i]);
                if (SUCCEEDED(dwriteFactory->CreateTextLayout(fw.c_str(), static_cast<UINT32>(fw.size()),
                        tfStreamFile, CONTENT_W - 64.0f, 29.0f, &fl))) {
                    fl->SetFontWeight(DWRITE_FONT_WEIGHT_SEMI_BOLD, { 0, static_cast<UINT32>(fw.size()) });
                    SetColor(nameColor);
                    rt->DrawTextLayout(D2D1::Point2F(CONTENT_X, ry), fl, brush);
                    fl->Release();
                }
            } else {
                DrawTextStr(files[i], tfStreamFile, D2D1::RectF(CONTENT_X, ry, CONTENT_R - 64.0f, ry + 29.0f), nameColor);
            }
            if (stText[0] != L'\0') {
                DrawTextStr(stText, tfStreamStatus, D2D1::RectF(CONTENT_R - 60.0f, ry, CONTENT_R, ry + 29.0f), stColor);
            }
        }

        D2D1_RECT_F pr = PrimaryBtnRect();
        DrawTextStr(L"正在本地写入，通常只需数秒", tfFooter,
            D2D1::RectF(CONTENT_X, pr.top, CONTENT_R, pr.bottom), theme.subtle);
    }

    void DrawViewDone() {
        // Minimal Resolve — NO top progress bar!
        const wchar_t* headline = isMigrate ? L"已切换至安装版。" : L"已安装就绪。";
        const wchar_t* copy = isMigrate
            ? L"旧版单文件已自动清理，原有设置与离线模型完整保留。"
            : L"启动后将静默驻留系统托盘，随时响应截图。";

        DrawTextStr(headline, tfDoneTitle, D2D1::RectF(CONTENT_X, 152.0f, CONTENT_R, 192.0f), theme.ink);
        DrawTextStr(copy, tfDoneCopy, D2D1::RectF(CONTENT_X, 196.0f, CONTENT_X + 340.0f, 236.0f), theme.muted);

        bool pathHover = (hoverId == HitId::OpenInstallDir);
        DrawTextStr(installDir, tfDonePath, DonePathRect(), pathHover ? theme.ink : theme.subtle, pathHover);

        D2D1_RECT_F linkR = OpenDirLinkRect();
        DrawTextStr(L"打开安装目录", tfLink, linkR, pathHover ? theme.ink : theme.muted, pathHover);

        DrawSecondaryButton(L"关闭", HitId::SecondaryClose);
        DrawPrimaryButton(L"立即启动");
    }

    void DrawViewError() {
        DrawTextStr(L"安装未完成", tfDoneTitle, D2D1::RectF(CONTENT_X, 152.0f, CONTENT_R, 192.0f), theme.ink);
        std::wstring msg = lastErrorText.empty() ? L"安装引擎未能完成写入，请检查权限或磁盘空间后重试。" : lastErrorText;
        DrawTextStr(msg, tfDoneCopy, D2D1::RectF(CONTENT_X, 196.0f, CONTENT_R, 260.0f), theme.muted);

        if (!lastLogPath.empty()) {
            bool logHover = (hoverId == HitId::OpenLogFile);
            DrawTextStr(L"查看日志", tfLink, ErrorLogLinkRect(), logHover ? theme.ink : theme.muted, logHover);
        }

        DrawSecondaryButton(L"返回", HitId::ErrorBack);
        DrawPrimaryButton(L"关闭");
    }

    void Render() {
        if (!hwnd || !rt) return;
        int targetW = static_cast<int>(std::ceil(CANVAS_W * dpiScale));
        int targetH = static_cast<int>(std::ceil(CANVAS_H * dpiScale));
        if (!EnsureDIB(targetW, targetH)) return;

        RECT bindRc{ 0, 0, targetW, targetH };
        if (FAILED(rt->BindDC(memDC, &bindRc))) return;
        rt->SetDpi(96.0f * dpiScale, 96.0f * dpiScale);

        rt->BeginDraw();
        rt->Clear(D2D1::ColorF(0, 0, 0, 0));

        rt->SetTransform(D2D1::Matrix3x2F::Translation(SHADOW_PAD, SHADOW_PAD));

        DrawShadow();

        // Main window clipped to G2 R=26
        rt->PushLayer(D2D1::LayerParameters(D2D1::InfiniteRect(), winClipGeom), nullptr);

        // Right workspace paper background
        SetColor(theme.panelBg);
        rt->FillRectangle(D2D1::RectF(0, 0, WIN_W, WIN_H), brush);

        DrawLeftStage();
        DrawWinControls();

        switch (view) {
            case ViewState::Initial:    DrawViewInitial();    break;
            case ViewState::Migrate:    DrawViewMigrate();    break;
            case ViewState::Installing: DrawViewInstalling(); break;
            case ViewState::Done:       DrawViewDone();       break;
            case ViewState::Error:      DrawViewError();      break;
        }

        rt->PopLayer();

        // Crisp 1px outer G2 R=26 border
        if (winBorderGeom) {
            SetColor(theme.ruleStrong);
            rt->DrawGeometry(winBorderGeom, brush, 1.0f);
        }

        rt->SetTransform(D2D1::Matrix3x2F::Identity());
        HRESULT hr = rt->EndDraw();
        if (hr == D2DERR_RECREATE_TARGET) {
            ReleaseD2D();
            InitD2D();
            return;
        }

        SIZE wndSize{ targetW, targetH };
        POINT ptSrc{ 0, 0 };
        BLENDFUNCTION blend{};
        blend.BlendOp = AC_SRC_OVER;
        blend.BlendFlags = 0;
        blend.SourceConstantAlpha = 255;
        blend.AlphaFormat = AC_SRC_ALPHA;
        UpdateLayeredWindow(hwnd, nullptr, nullptr, &wndSize, memDC, &ptSrc, 0, &blend, ULW_ALPHA);
    }

    void StartAnimTimer() {
        if (!animTimerActive && hwnd) {
            SetTimer(hwnd, TIMER_ANIM, 16, nullptr);
            animTimerActive = true;
        }
    }

    void TickAnimations() {
        bool anyMoving = false;
        const bool targets[3] = { optDesktop, optPath, optAutostart };
        for (int i = 0; i < 3; ++i) {
            float target = targets[i] ? 1.0f : 0.0f;
            float diff = target - toggleAnim[i];
            if (std::fabs(diff) > 0.01f) {
                toggleAnim[i] += diff * 0.28f;
                anyMoving = true;
            } else {
                toggleAnim[i] = target;
            }
        }

        if (view == ViewState::Installing) {
            float targetPct = static_cast<float>(progressPct);
            float diff = targetPct - displayPct;
            if (std::fabs(diff) > 0.25f) {
                displayPct += diff * 0.22f;
                anyMoving = true;
            } else {
                displayPct = targetPct;
            }
        }

        Render();

        if (!anyMoving && animTimerActive) {
            KillTimer(hwnd, TIMER_ANIM);
            animTimerActive = false;
        }
    }

    void PickInstallDir() {
        IFileOpenDialog* dlg = nullptr;
        if (FAILED(CoCreateInstance(CLSID_FileOpenDialog, nullptr, CLSCTX_INPROC_SERVER,
                IID_PPV_ARGS(&dlg)))) {
            return;
        }
        DWORD opts = 0;
        dlg->GetOptions(&opts);
        dlg->SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR);
        dlg->SetTitle(L"选择 yuSnip 安装目录");

        if (SUCCEEDED(dlg->Show(hwnd))) {
            IShellItem* item = nullptr;
            if (SUCCEEDED(dlg->GetResult(&item))) {
                PWSTR pszPath = nullptr;
                if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &pszPath)) && pszPath) {
                    std::wstring chosen = TrimTrailingSlash(pszPath);
                    CoTaskMemFree(pszPath);
                    // Append \yuSnip if user picked a parent folder not already named yuSnip
                    std::wstring leaf = GetFileNamePart(chosen);
                    if (_wcsicmp(leaf.c_str(), L"yuSnip") != 0) {
                        if (chosen.back() != L'\\') chosen += L'\\';
                        chosen += L"yuSnip";
                    }
                    installDir = chosen;
                    dirRequiresAdmin = DirectoryRequiresElevation(installDir);
                    Render();
                }
                item->Release();
            }
        }
        dlg->Release();
    }

    void ParseInnoLog(const std::wstring& logPath, ULONGLONG elapsedMs, int& outPct, int& outFileIdx, std::wstring& outPhase) {
        outPct = 4;
        outFileIdx = 0;
        outPhase = L"准备目录";

        HANDLE hFile = CreateFileW(logPath.c_str(), GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);

        if (hFile != INVALID_HANDLE_VALUE) {
            LARGE_INTEGER sz{};
            if (GetFileSizeEx(hFile, &sz) && sz.QuadPart > 0) {
                DWORD toRead = static_cast<DWORD>(std::min<LONGLONG>(sz.QuadPart, 256 * 1024));
                LARGE_INTEGER seek{};
                seek.QuadPart = sz.QuadPart - toRead;
                SetFilePointerEx(hFile, seek, nullptr, FILE_BEGIN);
                std::string text(toRead, '\0');
                DWORD got = 0;
                if (ReadFile(hFile, text.data(), toRead, &got, nullptr) && got > 0) {
                    text.resize(got);
                    // Normalize to lowercase ASCII for fast matching
                    for (char& ch : text) {
                        if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch + ('a' - 'A'));
                    }
                    auto has = [&](const char* needle) { return text.find(needle) != std::string::npos; };

                    if (has("yusnip.core.exe")) { outFileIdx = 0; outPct = std::max(outPct, 18); outPhase = L"部署核心程序"; }
                    if (has("libskiasharp.dll")) { outFileIdx = 1; outPct = std::max(outPct, 36); outPhase = L"释放原生运行库"; }
                    if (has("opencvsharpextern.dll")) { outFileIdx = 2; outPct = std::max(outPct, 54); outPhase = L"释放原生运行库"; }
                    if (has("onnxruntime.dll")) { outFileIdx = 3; outPct = std::max(outPct, 70); outPhase = L"释放原生运行库"; }
                    if (has("vcruntime140.dll")) { outFileIdx = 4; outPct = std::max(outPct, 84); outPhase = L"释放原生运行库"; }
                    if (has("creating shortcut") || has("setting permissions") || has("creating registry") || has("installation process succeeded")) {
                        outFileIdx = 5;
                        outPct = std::max(outPct, 92);
                        outPhase = isMigrate ? L"更新系统入口" : L"配置启动壳";
                    }
                    if (has("installation process succeeded")) {
                        outPct = 98;
                    }
                }
            }
            CloseHandle(hFile);
        }

        // Gentle time-based drift while Inno unpacks solid LZMA2 chunks so UI feels responsive
        int softFloor = std::min(88, static_cast<int>(elapsedMs / 180));
        if (softFloor > outPct) outPct = softFloor;
        if (outPct >= 82) outPhase = isMigrate ? L"更新系统入口" : L"配置启动壳";
        else if (outPct >= 22) outPhase = L"释放原生运行库";
        else if (outPct >= 8) outPhase = L"部署核心程序";
    }

    void StartInstall() {
        if (installRunning) return;
        installRunning = true;
        view = ViewState::Installing;
        progressPct = 0;
        displayPct = 0.0f;
        activeFileIdx = 0;
        phaseText = L"准备目录";
        lastErrorText.clear();
        Render();

        if (worker.joinable()) worker.join();

        const std::wstring dir = installDir;
        const bool desk = optDesktop;
        const bool addPath = optPath;
        const bool autoStart = optAutostart;
        const bool needAdmin = dirRequiresAdmin;
        const bool preview = isPreviewOnly;
        std::wstring self = selfPath;
        const bool hasPayload = !preview && HasValidPayload(self);

        // Same-folder Scheme A migration: rename running legacy exe in-place so Inno can write the new launcher
        if (isMigrate && !isPreviewMigrate && hasPayload) {
            std::wstring selfDir = GetDirectoryName(self);
            if (PathsEqualInsensitive(selfDir, dir)) {
                std::wstring renamed = self + L".legacy.tmp";
                if (MoveFileExW(self.c_str(), renamed.c_str(), MOVEFILE_REPLACE_EXISTING)) {
                    selfPath = renamed;
                    self = renamed;
                }
            }
        }

        worker = std::thread([this, dir, desk, addPath, autoStart, needAdmin, hasPayload, self]() {
            if (!hasPayload) {
                // Visual preview simulation when run without embedded Inno overlay
                const int steps[] = { 12, 26, 44, 62, 78, 90, 100 };
                for (int i = 0; i < 7; ++i) {
                    Sleep(220);
                    auto* snap = new ProgressSnapshot();
                    snap->percent = steps[i];
                    snap->activeFileIdx = std::min(5, i);
                    snap->phase = (steps[i] >= 82) ? (isMigrate ? L"更新系统入口" : L"配置启动壳")
                                : (steps[i] >= 22) ? L"释放原生运行库" : L"部署核心程序";
                    PostMessageW(hwnd, WM_APP_PROGRESS, 0, reinterpret_cast<LPARAM>(snap));
                }
                Sleep(240);
                PostMessageW(hwnd, WM_APP_DONE, 0, 0);
                return;
            }

            std::wstring enginePath = MakeUniqueTempFile(L"yusnip-engine", L".exe");
            std::wstring logPath = MakeUniqueTempFile(L"yusnip-install", L".log");
            lastLogPath = logPath;

            std::wstring extractErr;
            if (!ExtractPayloadToFile(self, enginePath, extractErr)) {
                auto* msg = new std::wstring(extractErr);
                PostMessageW(hwnd, WM_APP_ERROR, 0, reinterpret_cast<LPARAM>(msg));
                return;
            }

            std::wstring tasks;
            auto appendTask = [&](const wchar_t* t) {
                if (!tasks.empty()) tasks += L",";
                tasks += t;
            };
            if (desk) appendTask(L"desktopicon");
            if (addPath) appendTask(L"addpath");
            if (autoStart) appendTask(L"autostart");

            std::wstring params = L"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";
            params += L" /DIR=\"" + dir + L"\"";
            params += L" /TASKS=\"" + tasks + L"\"";
            params += L" /LOG=\"" + logPath + L"\"";

            bool needCoreElevate = false;
            EnsureRunningCoreClosedOrNeedElevation(needCoreElevate);
            bool elevateEngine = needAdmin || needCoreElevate;
            if (needAdmin) {
                params += L" /ALLUSERS";
            } else if (elevateEngine) {
                params += L" /CURRENTUSER";
            }

            HANDLE hProc = nullptr;
            bool canceled = false;

            if (elevateEngine) {
                SHELLEXECUTEINFOW sei{};
                sei.cbSize = sizeof(sei);
                sei.fMask = SEE_MASK_NOCLOSEPROCESS;
                sei.hwnd = hwnd;
                sei.lpVerb = L"runas";
                sei.lpFile = enginePath.c_str();
                sei.lpParameters = params.c_str();
                sei.nShow = SW_HIDE;
                if (!ShellExecuteExW(&sei)) {
                    DWORD e = GetLastError();
                    DeleteFileW(enginePath.c_str());
                    if (e == ERROR_CANCELLED) {
                        canceled = true;
                    } else {
                        auto* msg = new std::wstring(L"无法请求管理员权限（错误码 " + std::to_wstring(e) + L"）。");
                        PostMessageW(hwnd, WM_APP_ERROR, 0, reinterpret_cast<LPARAM>(msg));
                        return;
                    }
                } else {
                    hProc = sei.hProcess;
                }
            } else {
                std::wstring cmdLine = L"\"" + enginePath + L"\" " + params;
                std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
                mutableCmd.push_back(L'\0');

                STARTUPINFOW si{};
                si.cb = sizeof(si);
                PROCESS_INFORMATION pi{};
                if (!CreateProcessW(enginePath.c_str(), mutableCmd.data(), nullptr, nullptr, FALSE,
                        CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
                    DWORD e = GetLastError();
                    DeleteFileW(enginePath.c_str());
                    auto* msg = new std::wstring(L"无法启动安装引擎（错误码 " + std::to_wstring(e) + L"）。");
                    PostMessageW(hwnd, WM_APP_ERROR, 0, reinterpret_cast<LPARAM>(msg));
                    return;
                }
                CloseHandle(pi.hThread);
                hProc = pi.hProcess;
            }

            if (canceled) {
                PostMessageW(hwnd, WM_APP_CANCELED, 0, 0);
                return;
            }

            ULONGLONG startTick = GetTickCount64();
            DWORD exitCode = 1;
            for (;;) {
                DWORD waitRes = WaitForSingleObject(hProc, 80);
                int pct = 0, fidx = 0;
                std::wstring phase;
                ParseInnoLog(logPath, GetTickCount64() - startTick, pct, fidx, phase);

                auto* snap = new ProgressSnapshot{ pct, fidx, phase };
                PostMessageW(hwnd, WM_APP_PROGRESS, 0, reinterpret_cast<LPARAM>(snap));

                if (waitRes == WAIT_OBJECT_0) {
                    GetExitCodeProcess(hProc, &exitCode);
                    break;
                }
            }
            CloseHandle(hProc);

            for (int i = 0; i < 10; ++i) {
                if (DeleteFileW(enginePath.c_str()) || GetLastError() == ERROR_FILE_NOT_FOUND) break;
                Sleep(100);
            }

            if (exitCode == 0) {
                DeleteFileW(logPath.c_str());
                lastLogPath.clear();
                auto* snap = new ProgressSnapshot{ 100, 5, isMigrate ? L"更新系统入口" : L"配置启动壳" };
                PostMessageW(hwnd, WM_APP_PROGRESS, 0, reinterpret_cast<LPARAM>(snap));
                Sleep(260);
                PostMessageW(hwnd, WM_APP_DONE, 0, 0);
            } else {
                std::wstring errText = (exitCode == 5)
                    ? L"检测到现有 yuSnip 进程正在运行且无法自动关闭，请先右键托盘退出 yuSnip 后重试。"
                    : (L"安装引擎返回错误码 " + std::to_wstring(exitCode) + L"，请查看日志了解详情。");
                auto* msg = new std::wstring(errText);
                PostMessageW(hwnd, WM_APP_ERROR, 0, reinterpret_cast<LPARAM>(msg));
            }
        });
    }

    void FinishAndClose(bool launchApp) {
        std::wstring launcherPath = TrimTrailingSlash(installDir) + L"\\yuSnip.exe";
        if (isMigrate && !isPreviewMigrate && !engineCleanupScheduled) {
            UpdateStartupRunKeyIfLegacy(origSelfPath, launcherPath);
            if (!PathsEqualInsensitive(selfPath, launcherPath)) {
                ScheduleDeleteSelf(selfPath);
            }
            engineCleanupScheduled = true;
        }
        if (launchApp && FileExists(launcherPath)) {
            ShellExecuteW(nullptr, L"open", launcherPath.c_str(), nullptr,
                TrimTrailingSlash(installDir).c_str(), SW_SHOWNORMAL);
        }
        DestroyWindow(hwnd);
    }

    void HandleClick(HitId id) {
        switch (id) {
            case HitId::MinBtn:
                ShowWindow(hwnd, SW_MINIMIZE);
                break;
            case HitId::CloseBtn:
                if (installRunning) break;
                if (view == ViewState::Done) FinishAndClose(false);
                else DestroyWindow(hwnd);
                break;
            case HitId::ChangeDir:
                PickInstallDir();
                break;
            case HitId::ToggleDesktop:
                optDesktop = !optDesktop;
                StartAnimTimer();
                Render();
                break;
            case HitId::TogglePath:
                optPath = !optPath;
                StartAnimTimer();
                Render();
                break;
            case HitId::ToggleAutostart:
                optAutostart = !optAutostart;
                StartAnimTimer();
                Render();
                break;
            case HitId::PrimaryAction:
                if (view == ViewState::Initial || view == ViewState::Migrate) {
                    StartInstall();
                } else if (view == ViewState::Done) {
                    FinishAndClose(true);
                } else if (view == ViewState::Error) {
                    DestroyWindow(hwnd);
                }
                break;
            case HitId::SecondaryClose:
                if (view == ViewState::Done) FinishAndClose(false);
                else DestroyWindow(hwnd);
                break;
            case HitId::ErrorBack:
                view = isMigrate ? ViewState::Migrate : ViewState::Initial;
                Render();
                break;
            case HitId::OpenInstallDir:
                ShellExecuteW(nullptr, L"open", installDir.c_str(), nullptr, nullptr, SW_SHOWNORMAL);
                break;
            case HitId::OpenLogFile:
                if (!lastLogPath.empty()) {
                    ShellExecuteW(nullptr, L"open", lastLogPath.c_str(), nullptr, nullptr, SW_SHOWNORMAL);
                }
                break;
            default:
                break;
        }
    }

    void UpdateCursorForHit(HitId id) {
        bool isHand = (id == HitId::MinBtn || id == HitId::CloseBtn || id == HitId::ChangeDir ||
            id == HitId::ToggleDesktop || id == HitId::TogglePath || id == HitId::ToggleAutostart ||
            id == HitId::PrimaryAction || id == HitId::SecondaryClose ||
            id == HitId::OpenInstallDir || id == HitId::OpenLogFile || id == HitId::ErrorBack);
        if (installRunning && id == HitId::CloseBtn) isHand = false;
        SetCursor(LoadCursorW(nullptr, isHand ? IDC_HAND : IDC_ARROW));
    }

    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        App* app = reinterpret_cast<App*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (msg == WM_NCCREATE) {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
            app = static_cast<App*>(cs->lpCreateParams);
            app->hwnd = hwnd;
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(app));
            return TRUE;
        }
        if (!app) return DefWindowProcW(hwnd, msg, wParam, lParam);

        switch (msg) {
            case WM_MOUSEMOVE: {
                if (!app->trackingMouse) {
                    TRACKMOUSEEVENT tme{ sizeof(tme), TME_LEAVE, hwnd, 0 };
                    TrackMouseEvent(&tme);
                    app->trackingMouse = true;
                }
                float wx = GET_X_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                float wy = GET_Y_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                HitId hit = app->HitTest(wx, wy);
                if (hit != app->hoverId) {
                    app->hoverId = hit;
                    app->Render();
                }
                app->UpdateCursorForHit(hit);
                return 0;
            }
            case WM_MOUSELEAVE:
                app->trackingMouse = false;
                if (app->hoverId != HitId::None || app->pressedId != HitId::None) {
                    app->hoverId = HitId::None;
                    app->pressedId = HitId::None;
                    app->Render();
                }
                return 0;
            case WM_LBUTTONDOWN: {
                float wx = GET_X_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                float wy = GET_Y_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                HitId hit = app->HitTest(wx, wy);
                if (hit == HitId::DragArea) {
                    ReleaseCapture();
                    SendMessageW(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
                    return 0;
                }
                app->pressedId = hit;
                SetCapture(hwnd);
                app->Render();
                return 0;
            }
            case WM_LBUTTONUP: {
                float wx = GET_X_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                float wy = GET_Y_LPARAM(lParam) / app->dpiScale - SHADOW_PAD;
                HitId hit = app->HitTest(wx, wy);
                HitId wasPressed = app->pressedId;
                app->pressedId = HitId::None;
                ReleaseCapture();
                app->Render();
                if (hit != HitId::None && hit == wasPressed) {
                    app->HandleClick(hit);
                }
                return 0;
            }
            case WM_SETCURSOR:
                if (LOWORD(lParam) == HTCLIENT) {
                    app->UpdateCursorForHit(app->hoverId);
                    return TRUE;
                }
                break;
            case WM_KEYDOWN:
                if (wParam == VK_ESCAPE && !app->installRunning) {
                    if (app->view == ViewState::Done) app->FinishAndClose(false);
                    else DestroyWindow(hwnd);
                    return 0;
                }
                if (wParam == VK_RETURN && !app->installRunning) {
                    if (app->view == ViewState::Initial || app->view == ViewState::Migrate ||
                        app->view == ViewState::Done) {
                        app->HandleClick(HitId::PrimaryAction);
                        return 0;
                    }
                }
                break;
            case WM_TIMER:
                if (wParam == TIMER_ANIM) {
                    app->TickAnimations();
                    return 0;
                }
                break;
            case WM_DPICHANGED: {
                app->dpiScale = static_cast<float>(HIWORD(wParam)) / 96.0f;
                int w = static_cast<int>(std::ceil(CANVAS_W * app->dpiScale));
                int h = static_cast<int>(std::ceil(CANVAS_H * app->dpiScale));
                RECT* suggested = reinterpret_cast<RECT*>(lParam);
                SetWindowPos(hwnd, nullptr, suggested->left, suggested->top, w, h,
                    SWP_NOZORDER | SWP_NOACTIVATE);
                app->Render();
                return 0;
            }
            case WM_APP_PROGRESS: {
                auto* snap = reinterpret_cast<ProgressSnapshot*>(lParam);
                if (snap) {
                    if (snap->percent >= app->progressPct) app->progressPct = snap->percent;
                    if (snap->activeFileIdx >= app->activeFileIdx) app->activeFileIdx = snap->activeFileIdx;
                    if (!snap->phase.empty()) app->phaseText = snap->phase;
                    delete snap;
                    app->StartAnimTimer();
                    app->Render();
                }
                return 0;
            }
            case WM_APP_DONE:
                app->installRunning = false;
                app->progressPct = 100;
                app->displayPct = 100.0f;
                app->view = ViewState::Done;
                app->Render();
                return 0;
            case WM_APP_ERROR: {
                app->installRunning = false;
                auto* msgPtr = reinterpret_cast<std::wstring*>(lParam);
                app->lastErrorText = msgPtr ? *msgPtr : L"安装失败。";
                delete msgPtr;
                app->view = ViewState::Error;
                app->Render();
                return 0;
            }
            case WM_APP_CANCELED:
                app->installRunning = false;
                app->view = app->isMigrate ? ViewState::Migrate : ViewState::Initial;
                app->Render();
                return 0;
            case WM_SETTINGCHANGE:
                if (!app->isPreviewOnly) {
                    // Only follow live OS theme changes when no explicit --preview-light/dark override
                    bool dark = !DetectSystemLightTheme();
                    if (dark != app->isDark) {
                        app->isDark = dark;
                        app->theme = dark ? MakeDarkTheme() : MakeLightTheme();
                        app->Render();
                    }
                }
                break;
            case WM_CLOSE:
                if (app->installRunning) return 0;
                if (app->view == ViewState::Done) app->FinishAndClose(false);
                else DestroyWindow(hwnd);
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
};

static float GetSystemDpiScale() {
    UINT dpi = 96;
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    if (user32) {
        using GetDpiForSystemFn = UINT(WINAPI*)();
        auto fn = reinterpret_cast<GetDpiForSystemFn>(GetProcAddress(user32, "GetDpiForSystem"));
        if (fn) dpi = fn();
    }
    return static_cast<float>(dpi) / 96.0f;
}

int WINAPI wWinMain(HINSTANCE hInstance, HINSTANCE, LPWSTR, int) {
    const wchar_t* rawCmd = GetCommandLineW();
    std::wstring cmd(rawCmd ? rawCmd : L"");
    std::wstring argsTail = ExtractCmdArgsTail(rawCmd);
    std::wstring selfPath = GetSelfExePath();

    // 1. Silent passthrough mode: zero GUI, forward straight to embedded Inno engine
    if (HasFlag(argsTail, L"/VERYSILENT") || HasFlag(argsTail, L"/SILENT")) {
        return RunSilentPassthrough(selfPath, argsTail);
    }

    // 2. Initialize COM for IFileOpenDialog
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    App app;
    app.hInst = hInstance;
    app.selfPath = selfPath;
    app.origSelfPath = selfPath;
    app.installDir = DefaultInstallDir();
    std::wstring dirOverride = ExtractFlagValue(argsTail, L"--dir=");
    if (dirOverride.empty()) dirOverride = ExtractFlagValue(argsTail, L"/DIR=");
    if (!dirOverride.empty()) {
        app.installDir = TrimTrailingSlash(dirOverride);
    }
    app.dirRequiresAdmin = DirectoryRequiresElevation(app.installDir);
    app.dpiScale = GetSystemDpiScale();

    // Theme detection + preview overrides
    bool forceLight = HasFlag(argsTail, L"--preview-light");
    bool forceDark = HasFlag(argsTail, L"--preview-dark");
    app.isPreviewMigrate = HasFlag(argsTail, L"--preview-migrate");
    bool previewInstalling = HasFlag(argsTail, L"--preview-installing");
    bool previewDone = HasFlag(argsTail, L"--preview-done");
    app.isPreviewOnly = forceLight || forceDark || app.isPreviewMigrate || previewInstalling || previewDone || HasFlag(argsTail, L"--preview");

    if (forceDark) app.isDark = true;
    else if (forceLight) app.isDark = false;
    else app.isDark = !DetectSystemLightTheme();
    app.theme = app.isDark ? MakeDarkTheme() : MakeLightTheme();

    // Scheme A legacy single-file migration detection:
    // running as yuSnip.exe without adjacent app\yuSnip.Core.exe
    std::wstring selfName = GetFileNamePart(selfPath);
    std::wstring selfDir = GetDirectoryName(selfPath);
    bool isLegacyExe = (_wcsicmp(selfName.c_str(), L"yuSnip.exe") == 0) &&
                       !FileExists(selfDir + L"\\app\\yuSnip.Core.exe");
    app.isMigrate = isLegacyExe || app.isPreviewMigrate;
    if (previewDone) {
        app.view = ViewState::Done;
    } else if (previewInstalling) {
        app.view = ViewState::Installing;
        app.progressPct = 62;
        app.displayPct = 62.0f;
        app.activeFileIdx = 3;
        app.phaseText = L"释放原生运行库";
    } else {
        app.view = app.isMigrate ? ViewState::Migrate : ViewState::Initial;
    }

    if (!app.InitD2D()) {
        CoUninitialize();
        MessageBoxW(nullptr, L"无法初始化 Direct2D 图形界面。", L"yuSnip 安装程序", MB_ICONERROR);
        return 1;
    }

    const wchar_t* className = L"YuSnipSetupUIWindow";
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.style = CS_HREDRAW | CS_VREDRAW;
    wc.lpfnWndProc = App::WndProc;
    wc.hInstance = hInstance;
    wc.hIcon = LoadIconW(hInstance, MAKEINTRESOURCEW(1));
    wc.hIconSm = wc.hIcon;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.lpszClassName = className;
    RegisterClassExW(&wc);

    int w = static_cast<int>(std::ceil(CANVAS_W * app.dpiScale));
    int h = static_cast<int>(std::ceil(CANVAS_H * app.dpiScale));
    int screenW = GetSystemMetrics(SM_CXSCREEN);
    int screenH = GetSystemMetrics(SM_CYSCREEN);
    int posX = (screenW - w) / 2;
    int posY = (screenH - h) / 2;

    HWND hwnd = CreateWindowExW(
        WS_EX_LAYERED | WS_EX_APPWINDOW,
        className,
        L"yuSnip 安装程序",
        WS_POPUP | WS_MINIMIZEBOX | WS_SYSMENU,
        posX, posY, w, h,
        nullptr, nullptr, hInstance, &app
    );

    if (!hwnd) {
        CoUninitialize();
        return 1;
    }

    app.Render();
    ShowWindow(hwnd, SW_SHOWNORMAL);
    UpdateWindow(hwnd);

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    CoUninitialize();
    return 0;
}
