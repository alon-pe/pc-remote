// PC Remote lock-screen sign-in tile ("credential provider").
// Loaded by Windows' LogonUI.exe (as SYSTEM) when the PC is locked. It waits on the SYSTEM-only pipe
// \\.\pipe\PcRemoteUnlock.CP for the PC Remote unlock service, which sends the account to unlock with
// after it has verified a fingerprint-signed request from a trusted phone. Then it asks Windows to sign in.
#pragma once

#define WIN32_LEAN_AND_MEAN
#define SECURITY_WIN32
#ifndef NTDDI_VERSION
#define NTDDI_VERSION 0x0A000000 // Windows 10: enables the CPFG_* field GUIDs
#define _WIN32_WINNT 0x0A00
#endif
#include <windows.h>
#include <unknwn.h>
#include <credentialprovider.h>
#include <ntsecapi.h>
#include <sspi.h>
#include <shlwapi.h>
#include <strsafe.h>
#include <new>

// Must match UnlockSetup.ProviderClsid in the PC Remote app.
// {8F2B5C1E-4A6D-4E1B-9C3F-7D2A6B1E5C40}
static const CLSID CLSID_PcRemoteProvider = { 0x8f2b5c1e, 0x4a6d, 0x4e1b, { 0x9c, 0x3f, 0x7d, 0x2a, 0x6b, 0x1e, 0x5c, 0x40 } };

#define PCREMOTE_CP_PIPE L"\\\\.\\pipe\\PcRemoteUnlock.CP"

void DllAddRef();
void DllRelease();

enum FIELD_ID
{
    FI_TILEIMAGE = 0,
    FI_LABEL,
    FI_STATUS,
    FI_SUBMIT,
    FI_COUNT,
};

// Account handed over by the unlock service.
struct Approval
{
    wchar_t user[256];
    wchar_t domain[256];
    wchar_t password[512];
    wchar_t phone[128];
    void Clear() { SecureZeroMemory(this, sizeof(*this)); }
};

HRESULT PackUnlockLogon(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, const Approval& a, BYTE** out, DWORD* outSize);
HRESULT NegotiatePackage(ULONG* package);
