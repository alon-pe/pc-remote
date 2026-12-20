// Builds the KERB_INTERACTIVE_UNLOCK_LOGON buffer Windows expects from a credential provider
// (same layout as Microsoft's credential provider samples).
#include "Common.h"

static void InitString(UNICODE_STRING& us, const wchar_t* s)
{
    size_t len = wcslen(s) * sizeof(wchar_t);
    us.Length = (USHORT)len;
    us.MaximumLength = (USHORT)len;
    us.Buffer = const_cast<PWSTR>(s);
}

HRESULT PackUnlockLogon(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, const Approval& a, BYTE** out, DWORD* outSize)
{
    *out = nullptr;
    *outSize = 0;

    UNICODE_STRING domain, user, password;
    InitString(domain, a.domain);
    InitString(user, a.user);
    InitString(password, a.password);

    DWORD size = sizeof(KERB_INTERACTIVE_UNLOCK_LOGON) + domain.Length + user.Length + password.Length;
    BYTE* buf = (BYTE*)CoTaskMemAlloc(size);
    if (!buf) return E_OUTOFMEMORY;
    ZeroMemory(buf, size);

    auto* kiul = (KERB_INTERACTIVE_UNLOCK_LOGON*)buf;
    KERB_INTERACTIVE_LOGON& kil = kiul->Logon;
    kil.MessageType = (cpus == CPUS_UNLOCK_WORKSTATION) ? KerbWorkstationUnlockLogon : KerbInteractiveLogon;

    // Strings follow the struct; their Buffer fields hold offsets from the start of the buffer.
    BYTE* p = buf + sizeof(KERB_INTERACTIVE_UNLOCK_LOGON);
    auto pack = [&](UNICODE_STRING& dst, const UNICODE_STRING& src)
    {
        dst.Length = dst.MaximumLength = src.Length;
        CopyMemory(p, src.Buffer, src.Length);
        dst.Buffer = (PWSTR)(p - buf);
        p += src.Length;
    };
    pack(kil.LogonDomainName, domain);
    pack(kil.UserName, user);
    pack(kil.Password, password);

    *out = buf;
    *outSize = size;
    return S_OK;
}

HRESULT NegotiatePackage(ULONG* package)
{
    HANDLE lsa;
    if (LsaConnectUntrusted(&lsa) != 0) return E_FAIL;
    LSA_STRING name;
    name.Buffer = (PCHAR)"Negotiate";
    name.Length = (USHORT)strlen(name.Buffer);
    name.MaximumLength = name.Length + 1;
    NTSTATUS st = LsaLookupAuthenticationPackage(lsa, &name, package);
    LsaDeregisterLogonProcess(lsa);
    return st == 0 ? S_OK : E_FAIL;
}
