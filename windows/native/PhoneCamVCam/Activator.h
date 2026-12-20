// Aktywator (IMFActivate) zwracany przez fabrykę klas. Frame Server tworzy obiekt COM
// po CLSID, a potem woła ActivateObject, żeby dostać właściwe źródło mediów.
// Atrybuty IMFAttributes są delegowane do zwykłego magazynu MF.
#pragma once

#include "Common.h"
#include "MediaSource.h"

namespace phonecam
{
    class Activator final
        : public Microsoft::WRL::RuntimeClass<
              Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
              Microsoft::WRL::FtmBase,
              Microsoft::WRL::ChainInterfaces<IMFActivate, IMFAttributes>>,
          private ModuleObject
    {
    public:
        HRESULT RuntimeClassInitialize();

        // IMFActivate
        IFACEMETHODIMP ActivateObject(REFIID riid, void** object) override;
        IFACEMETHODIMP ShutdownObject() override;
        IFACEMETHODIMP DetachObject() override;

        // IMFAttributes
        IFACEMETHODIMP GetItem(REFGUID key, PROPVARIANT* itemValue) override { return m_attributes->GetItem(key, itemValue); }
        IFACEMETHODIMP GetItemType(REFGUID key, MF_ATTRIBUTE_TYPE* type) override { return m_attributes->GetItemType(key, type); }
        IFACEMETHODIMP CompareItem(REFGUID key, REFPROPVARIANT itemValue, BOOL* result) override { return m_attributes->CompareItem(key, itemValue, result); }
        IFACEMETHODIMP Compare(IMFAttributes* theirs, MF_ATTRIBUTES_MATCH_TYPE matchType, BOOL* result) override { return m_attributes->Compare(theirs, matchType, result); }
        IFACEMETHODIMP GetUINT32(REFGUID key, UINT32* itemValue) override { return m_attributes->GetUINT32(key, itemValue); }
        IFACEMETHODIMP GetUINT64(REFGUID key, UINT64* itemValue) override { return m_attributes->GetUINT64(key, itemValue); }
        IFACEMETHODIMP GetDouble(REFGUID key, double* itemValue) override { return m_attributes->GetDouble(key, itemValue); }
        IFACEMETHODIMP GetGUID(REFGUID key, GUID* itemValue) override { return m_attributes->GetGUID(key, itemValue); }
        IFACEMETHODIMP GetStringLength(REFGUID key, UINT32* length) override { return m_attributes->GetStringLength(key, length); }
        IFACEMETHODIMP GetString(REFGUID key, LPWSTR itemValue, UINT32 size, UINT32* length) override { return m_attributes->GetString(key, itemValue, size, length); }
        IFACEMETHODIMP GetAllocatedString(REFGUID key, LPWSTR* itemValue, UINT32* length) override { return m_attributes->GetAllocatedString(key, itemValue, length); }
        IFACEMETHODIMP GetBlobSize(REFGUID key, UINT32* size) override { return m_attributes->GetBlobSize(key, size); }
        IFACEMETHODIMP GetBlob(REFGUID key, UINT8* buffer, UINT32 size, UINT32* blobSize) override { return m_attributes->GetBlob(key, buffer, size, blobSize); }
        IFACEMETHODIMP GetAllocatedBlob(REFGUID key, UINT8** buffer, UINT32* size) override { return m_attributes->GetAllocatedBlob(key, buffer, size); }
        IFACEMETHODIMP GetUnknown(REFGUID key, REFIID riid, LPVOID* object) override { return m_attributes->GetUnknown(key, riid, object); }
        IFACEMETHODIMP SetItem(REFGUID key, REFPROPVARIANT itemValue) override { return m_attributes->SetItem(key, itemValue); }
        IFACEMETHODIMP DeleteItem(REFGUID key) override { return m_attributes->DeleteItem(key); }
        IFACEMETHODIMP DeleteAllItems() override { return m_attributes->DeleteAllItems(); }
        IFACEMETHODIMP SetUINT32(REFGUID key, UINT32 itemValue) override { return m_attributes->SetUINT32(key, itemValue); }
        IFACEMETHODIMP SetUINT64(REFGUID key, UINT64 itemValue) override { return m_attributes->SetUINT64(key, itemValue); }
        IFACEMETHODIMP SetDouble(REFGUID key, double itemValue) override { return m_attributes->SetDouble(key, itemValue); }
        IFACEMETHODIMP SetGUID(REFGUID key, REFGUID itemValue) override { return m_attributes->SetGUID(key, itemValue); }
        IFACEMETHODIMP SetString(REFGUID key, LPCWSTR itemValue) override { return m_attributes->SetString(key, itemValue); }
        IFACEMETHODIMP SetBlob(REFGUID key, const UINT8* buffer, UINT32 size) override { return m_attributes->SetBlob(key, buffer, size); }
        IFACEMETHODIMP SetUnknown(REFGUID key, IUnknown* itemValue) override { return m_attributes->SetUnknown(key, itemValue); }
        IFACEMETHODIMP LockStore() override { return m_attributes->LockStore(); }
        IFACEMETHODIMP UnlockStore() override { return m_attributes->UnlockStore(); }
        IFACEMETHODIMP GetCount(UINT32* count) override { return m_attributes->GetCount(count); }
        IFACEMETHODIMP GetItemByIndex(UINT32 index, GUID* key, PROPVARIANT* itemValue) override { return m_attributes->GetItemByIndex(index, key, itemValue); }
        IFACEMETHODIMP CopyAllItems(IMFAttributes* destination) override { return m_attributes->CopyAllItems(destination); }

    private:
        std::mutex m_lock;
        ComPtr<IMFAttributes> m_attributes;
        ComPtr<MediaSource> m_source;
    };

    // Fabryka klas dla CLSID_PhoneCamVCamSource. Zwraca aktywator; jeśli ktoś prosi wprost
    // o interfejs źródła (np. IMFMediaSource), tworzy źródło bez aktywatora.
    class ClassFactory final
        : public Microsoft::WRL::RuntimeClass<
              Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,
              IClassFactory>,
          private ModuleObject
    {
    public:
        IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** object) override;
        IFACEMETHODIMP LockServer(BOOL lock) override;
    };
}
