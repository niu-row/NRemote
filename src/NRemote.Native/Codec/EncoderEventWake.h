#pragma once
#include <Windows.h>
#include <mfidl.h>
#include <mferror.h>
#include <wrl/client.h>
#include <atomic>
#include <mutex>
#include <utility>

namespace nr {
// One outstanding event subscription. EndGetEvent always executes in the
// callback, while the encoder worker alone consumes events and operates MFT.
// Stop detaches the event generator before the transform is shut down;
// a late callback retains only this small object, never the encoder.
class EncoderEventWake final : public IMFAsyncCallback {
public:
    explicit EncoderEventWake(IMFMediaEventGenerator* events):
        events_(events),ready_(CreateEventW(nullptr,TRUE,FALSE,nullptr)){}
    ~EncoderEventWake(){if(ready_)CloseHandle(ready_);}
    HANDLE Handle()const noexcept{return ready_;}

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID id,void** result) override{
        if(!result)return E_POINTER;
        *result=nullptr;
        if(id!=__uuidof(IUnknown)&&id!=__uuidof(IMFAsyncCallback))return E_NOINTERFACE;
        *result=static_cast<IMFAsyncCallback*>(this);
        AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return ++references_;}
    ULONG STDMETHODCALLTYPE Release() override{
        const auto remaining=--references_;
        if(!remaining)delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE GetParameters(DWORD*,DWORD*) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult* result) override{
        std::lock_guard lock(gate_);
        if(stopped_)return S_OK;
        status_=events_->EndGetEvent(result,event_.ReleaseAndGetAddressOf());
        armed_=false;completed_=true;
        SetEvent(ready_);
        return S_OK;
    }

    // Called on the media worker only, after synchronous draining found
    // the queue empty. Never subscribe twice or call GetEvent while armed.
    HRESULT Arm(){
        {
            std::lock_guard lock(gate_);
            if(stopped_)return MF_E_SHUTDOWN;
            if(armed_||completed_)return S_OK;
            ResetEvent(ready_);armed_=true;
        }
        // Stop and Arm have the same owner thread. Do not hold the mutex
        // across BeginGetEvent, which schedules the completion callback.
        const auto hr=events_->BeginGetEvent(this,nullptr);
        if(FAILED(hr)){
            std::lock_guard lock(gate_);armed_=false;
        }
        return hr;
    }
    HRESULT Take(Microsoft::WRL::ComPtr<IMFMediaEvent>& event){
        std::lock_guard lock(gate_);
        if(stopped_)return MF_E_SHUTDOWN;
        if(armed_)return S_FALSE;
        if(!completed_)return S_OK;
        completed_=false;ResetEvent(ready_);
        event=std::move(event_);
        return status_;
    }
    void Stop(){
        // Serialize against EndGetEvent, and break the MFT/COM callback
        // reference cycle before the worker releases the transform.
        Microsoft::WRL::ComPtr<IMFMediaEventGenerator> events;
        {
            std::lock_guard lock(gate_);
            stopped_=true;events=std::move(events_);event_.Reset();
            SetEvent(ready_);
        }
    }
private:
    std::atomic<ULONG> references_{1};
    Microsoft::WRL::ComPtr<IMFMediaEventGenerator> events_;
    HANDLE ready_;
    std::mutex gate_;
    Microsoft::WRL::ComPtr<IMFMediaEvent> event_;
    HRESULT status_=S_OK;
    bool armed_=false,completed_=false,stopped_=false;
};
}
