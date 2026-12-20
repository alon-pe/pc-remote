#include "Common.h"

static LONG g_refs = 0;
void DllAddRef() { InterlockedIncrement(&g_refs); }
void DllRelease() { InterlockedDecrement(&g_refs); }

HRESULT CreateProvider(REFIID riid, void** ppv);

class CClassFactory final : public IClassFactory
{
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB qit[] = { QITABENT(CClassFactory, IClassFactory), {} };
        return QISearch(this, qit, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { DllAddRef(); return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { DllRelease(); return 1; }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        return CreateProvider(riid, ppv);
    }
    IFACEMETHODIMP LockServer(BOOL lock) override { lock ? DllAddRef() : DllRelease(); return S_OK; }
};

static CClassFactory g_factory;

STDAPI DllCanUnloadNow() { return g_refs > 0 ? S_FALSE : S_OK; }

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    if (!IsEqualCLSID(clsid, CLSID_PcRemoteProvider)) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
