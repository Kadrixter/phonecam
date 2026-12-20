#include "Activator.h"

namespace phonecam
{
    HRESULT Activator::RuntimeClassInitialize()
    {
        return MFCreateAttributes(&m_attributes, 4);
    }

    IFACEMETHODIMP Activator::ActivateObject(REFIID riid, void** object)
    {
        if (object == nullptr)
        {
            return E_POINTER;
        }
        *object = nullptr;

        std::lock_guard lock(m_lock);
        if (m_source == nullptr)
        {
            PC_RETURN_IF_FAILED(Microsoft::WRL::MakeAndInitialize<MediaSource>(&m_source));
        }
        return m_source.CopyTo(riid, object);
    }

    IFACEMETHODIMP Activator::ShutdownObject()
    {
        ComPtr<MediaSource> source;
        {
            std::lock_guard lock(m_lock);
            source = std::move(m_source);
        }
        if (source != nullptr)
        {
            source->Shutdown();
        }
        return S_OK;
    }

    IFACEMETHODIMP Activator::DetachObject()
    {
        std::lock_guard lock(m_lock);
        m_source.Reset();
        return S_OK;
    }

    IFACEMETHODIMP ClassFactory::CreateInstance(IUnknown* outer, REFIID riid, void** object)
    {
        if (object == nullptr)
        {
            return E_POINTER;
        }
        *object = nullptr;
        if (outer != nullptr)
        {
            return CLASS_E_NOAGGREGATION;
        }

        ComPtr<Activator> activator;
        PC_RETURN_IF_FAILED(Microsoft::WRL::MakeAndInitialize<Activator>(&activator));
        HRESULT hr = activator.CopyTo(riid, object);
        if (hr != E_NOINTERFACE)
        {
            return hr;
        }

        ComPtr<MediaSource> source;
        PC_RETURN_IF_FAILED(Microsoft::WRL::MakeAndInitialize<MediaSource>(&source));
        return source.CopyTo(riid, object);
    }

    IFACEMETHODIMP ClassFactory::LockServer(BOOL lock)
    {
        if (lock)
        {
            ModuleLockCount().fetch_add(1);
        }
        else
        {
            ModuleLockCount().fetch_sub(1);
        }
        return S_OK;
    }
}
