#include "Common.h"
#include <initguid.h>
#include <shlguid.h> // CPFG_* field GUIDs (defined here thanks to initguid.h)

// ============================================================================ the tile (credential)

class CCredential final : public ICredentialProviderCredential
{
public:
    CCredential() { DllAddRef(); ZeroMemory(&_approval, sizeof(_approval)); }
    ~CCredential() { _approval.Clear(); DllRelease(); }

    CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus = CPUS_UNLOCK_WORKSTATION;

    void SetApproval(const Approval& a) { _approval = a; _hasApproval = true; }
    bool HasApproval() const { return _hasApproval; }

    // IUnknown
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB qit[] = { QITABENT(CCredential, ICredentialProviderCredential), {} };
        return QISearch(this, qit, riid, ppv);
    }

    // ICredentialProviderCredential
    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents*) override { return S_OK; }
    IFACEMETHODIMP UnAdvise() override { return S_OK; }
    IFACEMETHODIMP SetSelected(BOOL* autoLogon) override { *autoLogon = _hasApproval; return S_OK; }
    IFACEMETHODIMP SetDeselected() override { return S_OK; }

    IFACEMETHODIMP GetFieldState(DWORD id, CREDENTIAL_PROVIDER_FIELD_STATE* state, CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* istate) override
    {
        if (id >= FI_COUNT) return E_INVALIDARG;
        *state = (id == FI_TILEIMAGE) ? CPFS_DISPLAY_IN_BOTH : (id == FI_LABEL ? CPFS_DISPLAY_IN_BOTH : CPFS_DISPLAY_IN_SELECTED_TILE);
        *istate = CPFIS_NONE;
        return S_OK;
    }

    IFACEMETHODIMP GetStringValue(DWORD id, LPWSTR* value) override
    {
        switch (id)
        {
        case FI_LABEL: return SHStrDupW(L"PC Remote", value);
        case FI_STATUS:
        {
            wchar_t text[256];
            if (_hasApproval) StringCchPrintfW(text, ARRAYSIZE(text), L"Unlocking with %s…", _approval.phone);
            else StringCchCopyW(text, ARRAYSIZE(text), L"Open PC Remote on your phone and tap Unlock PC.");
            return SHStrDupW(text, value);
        }
        default: return E_INVALIDARG;
        }
    }

    IFACEMETHODIMP GetBitmapValue(DWORD, HBITMAP*) override { return E_NOTIMPL; } // Windows shows its default picture
    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL*, LPWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetSubmitButtonValue(DWORD id, DWORD* adjacentTo) override
    {
        if (id != FI_SUBMIT) return E_INVALIDARG;
        *adjacentTo = FI_STATUS;
        return S_OK;
    }
    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD*, DWORD*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, LPWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetStringValue(DWORD, LPCWSTR) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) override { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD) override { return E_NOTIMPL; }

    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* resp, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* cs,
                                    LPWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* statusIcon) override
    {
        *statusText = nullptr;
        *statusIcon = CPSI_NONE;
        ZeroMemory(cs, sizeof(*cs));

        if (!_hasApproval)
        {
            // Submit pressed before the phone approved: nothing to send yet.
            *resp = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
            SHStrDupW(L"Waiting for your phone. Tap Unlock PC in PC Remote.", statusText);
            *statusIcon = CPSI_WARNING;
            return S_OK;
        }

        HRESULT hr = PackUnlockLogon(cpus, _approval, &cs->rgbSerialization, &cs->cbSerialization);
        _approval.Clear();
        _hasApproval = false;
        if (FAILED(hr)) return hr;

        ULONG package;
        hr = NegotiatePackage(&package);
        if (FAILED(hr))
        {
            SecureZeroMemory(cs->rgbSerialization, cs->cbSerialization);
            CoTaskMemFree(cs->rgbSerialization);
            cs->rgbSerialization = nullptr;
            return hr;
        }
        cs->ulAuthenticationPackage = package;
        cs->clsidCredentialProvider = CLSID_PcRemoteProvider;
        *resp = CPGSR_RETURN_CREDENTIAL_FINISHED;
        return S_OK;
    }

    IFACEMETHODIMP ReportResult(NTSTATUS status, NTSTATUS, LPWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* statusIcon) override
    {
        *statusText = nullptr;
        *statusIcon = CPSI_NONE;
        if (status != 0)
        {
            SHStrDupW(L"Windows didn't accept the saved password. If you changed it, enter the new one in PC Remote on the PC.", statusText);
            *statusIcon = CPSI_ERROR;
        }
        return S_OK;
    }

private:
    LONG _ref = 1;
    Approval _approval;
    bool _hasApproval = false;
};

// ============================================================================ the provider

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR s_fields[FI_COUNT] =
{
    { FI_TILEIMAGE, CPFT_TILE_IMAGE, const_cast<LPWSTR>(L"Image"), CPFG_CREDENTIAL_PROVIDER_LOGO },
    { FI_LABEL, CPFT_LARGE_TEXT, const_cast<LPWSTR>(L"PC Remote"), CPFG_CREDENTIAL_PROVIDER_LABEL },
    { FI_STATUS, CPFT_SMALL_TEXT, const_cast<LPWSTR>(L"Status") },
    { FI_SUBMIT, CPFT_SUBMIT_BUTTON, const_cast<LPWSTR>(L"Submit") },
};

class CProvider final : public ICredentialProvider
{
public:
    CProvider() { DllAddRef(); InitializeCriticalSection(&_lock); }
    ~CProvider()
    {
        StopListener();
        if (_cred) _cred->Release();
        DeleteCriticalSection(&_lock);
        DllRelease();
    }

    // IUnknown
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB qit[] = { QITABENT(CProvider, ICredentialProvider), {} };
        return QISearch(this, qit, riid, ppv);
    }

    // ICredentialProvider
    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD) override
    {
        // Version 1: only unlocking a locked session (not first sign-in, not UAC/credential prompts).
        if (cpus != CPUS_UNLOCK_WORKSTATION) return E_NOTIMPL;
        _cpus = cpus;
        if (!_cred)
        {
            _cred = new (std::nothrow) CCredential();
            if (!_cred) return E_OUTOFMEMORY;
            _cred->cpus = cpus;
        }
        return S_OK;
    }

    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override { return E_NOTIMPL; }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* events, UINT_PTR context) override
    {
        EnterCriticalSection(&_lock);
        if (_events) _events->Release();
        _events = events;
        _events->AddRef();
        _context = context;
        LeaveCriticalSection(&_lock);
        StartListener();
        return S_OK;
    }

    IFACEMETHODIMP UnAdvise() override
    {
        StopListener();
        EnterCriticalSection(&_lock);
        if (_events) { _events->Release(); _events = nullptr; }
        LeaveCriticalSection(&_lock);
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* count) override { *count = FI_COUNT; return S_OK; }

    IFACEMETHODIMP GetFieldDescriptorAt(DWORD index, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** out) override
    {
        *out = nullptr;
        if (index >= FI_COUNT) return E_INVALIDARG;
        auto* d = (CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*)CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR));
        if (!d) return E_OUTOFMEMORY;
        *d = s_fields[index];
        HRESULT hr = SHStrDupW(s_fields[index].pszLabel, &d->pszLabel);
        if (FAILED(hr)) { CoTaskMemFree(d); return hr; }
        *out = d;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* count, DWORD* defaultIndex, BOOL* autoLogon) override
    {
        EnterCriticalSection(&_lock);
        bool approved = _cred && _cred->HasApproval();
        LeaveCriticalSection(&_lock);
        *count = _cred ? 1 : 0;
        // When the phone has approved, make our tile the default and sign in straight away.
        *defaultIndex = approved ? 0 : CREDENTIAL_PROVIDER_NO_DEFAULT;
        *autoLogon = approved;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialAt(DWORD index, ICredentialProviderCredential** out) override
    {
        *out = nullptr;
        if (index != 0 || !_cred) return E_INVALIDARG;
        return _cred->QueryInterface(IID_PPV_ARGS(out));
    }

private:
    // ---- listener: waits on the unlock service's pipe for an approval

    void StartListener()
    {
        if (_thread) return;
        _stop = false;
        AddRef();
        _thread = CreateThread(nullptr, 0, [](LPVOID p) -> DWORD
        {
            auto* self = (CProvider*)p;
            self->Listen();
            self->Release();
            return 0;
        }, this, 0, nullptr);
        if (!_thread) Release();
    }

    void StopListener()
    {
        if (!_thread) return;
        _stop = true;
        CancelSynchronousIo(_thread);       // unblocks ReadFile / pipe wait
        WaitForSingleObject(_thread, 3000);
        CloseHandle(_thread);
        _thread = nullptr;
    }

    void Listen()
    {
        while (!_stop)
        {
            HANDLE pipe = CreateFileW(PCREMOTE_CP_PIPE, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
            if (pipe == INVALID_HANDLE_VALUE)
            {
                // Service not running yet (or busy with a previous tile): try again shortly.
                for (int i = 0; i < 10 && !_stop; i++) Sleep(100);
                continue;
            }

            char buf[2048];
            size_t used = 0;
            while (!_stop)
            {
                DWORD n = 0;
                if (!ReadFile(pipe, buf + used, (DWORD)(sizeof(buf) - 1 - used), &n, nullptr) || n == 0) break;
                used += n;
                buf[used] = 0;
                char* nl;
                while ((nl = strchr(buf, '\n')) != nullptr)
                {
                    *nl = 0;
                    if (nl > buf && nl[-1] == '\r') nl[-1] = 0;
                    HandleLine(buf);
                    size_t consumed = (nl - buf) + 1;
                    SecureZeroMemory(buf, consumed);
                    memmove(buf, buf + consumed, used - consumed);
                    used -= consumed;
                    buf[used] = 0;
                }
                if (used >= sizeof(buf) - 1) used = 0; // garbage: drop it
            }
            SecureZeroMemory(buf, sizeof(buf));
            CloseHandle(pipe);
        }
    }

    void HandleLine(char* line)
    {
        // APPROVED \t user \t domain \t password \t phone name
        if (strncmp(line, "APPROVED\t", 9) != 0) return;
        char* parts[4] = {};
        char* p = line + 9;
        for (int i = 0; i < 4; i++)
        {
            parts[i] = p;
            char* tab = strchr(p, '\t');
            if (!tab) { if (i < 3) return; break; }
            *tab = 0;
            p = tab + 1;
        }

        Approval a;
        ZeroMemory(&a, sizeof(a));
        MultiByteToWideChar(CP_UTF8, 0, parts[0], -1, a.user, ARRAYSIZE(a.user));
        MultiByteToWideChar(CP_UTF8, 0, parts[1], -1, a.domain, ARRAYSIZE(a.domain));
        MultiByteToWideChar(CP_UTF8, 0, parts[2], -1, a.password, ARRAYSIZE(a.password));
        MultiByteToWideChar(CP_UTF8, 0, parts[3], -1, a.phone, ARRAYSIZE(a.phone));
        SecureZeroMemory(parts[2], strlen(parts[2]));

        ICredentialProviderEvents* events = nullptr;
        UINT_PTR context = 0;
        EnterCriticalSection(&_lock);
        if (_cred) _cred->SetApproval(a);
        events = _events;
        if (events) events->AddRef();
        context = _context;
        LeaveCriticalSection(&_lock);
        a.Clear();

        // Tell LogonUI to ask us again: GetCredentialCount now says "sign in with this tile".
        if (events) { events->CredentialsChanged(context); events->Release(); }
    }

    LONG _ref = 1;
    CRITICAL_SECTION _lock;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus = CPUS_INVALID;
    CCredential* _cred = nullptr;
    ICredentialProviderEvents* _events = nullptr;
    UINT_PTR _context = 0;
    HANDLE _thread = nullptr;
    volatile bool _stop = false;
};

HRESULT CreateProvider(REFIID riid, void** ppv)
{
    auto* p = new (std::nothrow) CProvider();
    if (!p) return E_OUTOFMEMORY;
    HRESULT hr = p->QueryInterface(riid, ppv);
    p->Release();
    return hr;
}
