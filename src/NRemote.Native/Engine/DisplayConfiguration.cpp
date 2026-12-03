#include "nremote_native.h"
#include <Windows.h>
#include <ShellScalingApi.h>
#include <cfgmgr32.h>
#include <initguid.h>
#include <devpkey.h>
#include <algorithm>
#include <vector>
#include <string>
#include <memory>
#include <cmath>
#include <new>
#include <cwchar>

namespace {
struct Config {
    std::vector<DISPLAYCONFIG_PATH_INFO> paths;
    std::vector<DISPLAYCONFIG_MODE_INFO> modes;
};
struct Target {
    NrDisplayState state{};
    DISPLAYCONFIG_PATH_INFO path{};
};
constexpr UINT32 InvalidIndex=DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
constexpr uint32_t Scales[]={100,125,150,175,200,225,250,300,350,400,450,500};
constexpr size_t ScaleCount=sizeof(Scales)/sizeof(Scales[0]);

HRESULT winerr(LONG result) {return result==ERROR_SUCCESS?S_OK:HRESULT_FROM_WIN32(result);}
bool same_luid(LUID a,LUID b){return a.LowPart==b.LowPart && a.HighPart==b.HighPart;}
bool same_source(const DISPLAYCONFIG_PATH_SOURCE_INFO& a,const DISPLAYCONFIG_PATH_SOURCE_INFO& b) {
    return same_luid(a.adapterId,b.adapterId)&&a.id==b.id;
}
bool same_target(const DISPLAYCONFIG_PATH_TARGET_INFO& a,const DISPLAYCONFIG_PATH_TARGET_INFO& b) {
    return same_luid(a.adapterId,b.adapterId)&&a.id==b.id;
}
bool same_identity(const NrDisplayState& a,const NrDisplayState& b) {
    return a.managed_virtual==b.managed_virtual && a.target_id==b.target_id && _wcsicmp(a.adapter,b.adapter)==0 &&
        _wcsicmp(a.monitor,b.monitor)==0;
}
bool same_mode(const NrMode& a,const NrMode& b) {
    return a.width==b.width && a.height==b.height && a.refresh_millihz==b.refresh_millihz;
}
bool same_state(const NrDisplayState& a,const NrDisplayState& b) {
    return same_identity(a,b) && a.active==b.active && (!a.active ||
        (a.x==b.x && a.y==b.y && a.rotation==b.rotation && same_mode(a.mode,b.mode)));
}
HRESULT query(UINT32 flags,Config& cfg) {
    for(unsigned retry=0;retry<5;++retry) {
        UINT32 p=0,m=0;
        LONG hr=GetDisplayConfigBufferSizes(flags,&p,&m);
        if(hr!=ERROR_SUCCESS)return winerr(hr);
        if(p>4096 || m>8192)return E_UNEXPECTED;
        cfg.paths.resize(p);cfg.modes.resize(m);
        hr=QueryDisplayConfig(flags,&p,cfg.paths.data(),&m,cfg.modes.data(),nullptr);
        if(hr==ERROR_INSUFFICIENT_BUFFER)continue;
        if(hr!=ERROR_SUCCESS)return winerr(hr);
        cfg.paths.resize(p);cfg.modes.resize(m);
        return S_OK;
    }
    return HRESULT_FROM_WIN32(ERROR_RETRY);
}

enum class AdapterKind { Unknown, PhysicalGpu, DedicatedVirtual };

bool interface_node(const wchar_t* interface_path,DEVINST& node) {
    wchar_t instance[512]{};
    DEVPROPTYPE type=0;ULONG bytes=sizeof(instance);
    if(CM_Get_Device_Interface_PropertyW(interface_path,&DEVPKEY_Device_InstanceId,&type,
        reinterpret_cast<PBYTE>(instance),&bytes,0)!=CR_SUCCESS || type!=DEVPROP_TYPE_STRING ||
        !bytes || bytes>sizeof(instance))return false;
    instance[511]=0;
    return CM_Locate_DevNodeW(&node,instance,CM_LOCATE_DEVNODE_NORMAL)==CR_SUCCESS;
}
AdapterKind node_kind(DEVINST node) {
    // Require the actual hardware ID and an explicit local administrator
    // enrollment of this exact PnP instance for third-party virtual outputs.
    wchar_t instance[512]{};
    if(CM_Get_Device_IDW(node,instance,_countof(instance),0)!=CR_SUCCESS)return AdapterKind::Unknown;
    wchar_t ids[1024]{};
    ULONG reg=0;ULONG bytes=sizeof(ids);
    if(CM_Get_DevNode_Registry_PropertyW(node,CM_DRP_HARDWAREID,&reg,ids,&bytes,0)!=CR_SUCCESS ||
        reg!=REG_MULTI_SZ || bytes>sizeof(ids))return AdapterKind::Unknown;
    ids[1023]=ids[1022]=0;
    bool is_vdd=false,is_pci=false;
    for(const wchar_t* p=ids;*p;p+=wcslen(p)+1) {
        if(_wcsicmp(p,L"ROOT\\MTTVDD")==0)is_vdd=true;
        if(_wcsnicmp(p,L"PCI\\VEN_",8)==0)is_pci=true;
    }
    if(is_vdd) {
        wchar_t enrolled[512]{};
        DWORD length=sizeof(enrolled);
        if(RegGetValueW(HKEY_LOCAL_MACHINE,L"SOFTWARE\\NRemote\\DisplayProvider",L"InstanceId",
            RRF_RT_REG_SZ|RRF_SUBKEY_WOW6464KEY,nullptr,enrolled,&length)==ERROR_SUCCESS &&
            enrolled[0] && _wcsicmp(instance,enrolled)==0) {
            wchar_t qualified_version[64]{},current_version[64]{};
            DWORD size=sizeof(qualified_version);
            DEVPROPTYPE property_type=0;ULONG property_size=sizeof(current_version);
            if(RegGetValueW(HKEY_LOCAL_MACHINE,L"SOFTWARE\\NRemote\\DisplayProvider",L"DriverVersion",
                RRF_RT_REG_SZ|RRF_SUBKEY_WOW6464KEY,nullptr,qualified_version,&size)==ERROR_SUCCESS &&
                CM_Get_DevNode_PropertyW(node,&DEVPKEY_Device_DriverVersion,&property_type,
                    reinterpret_cast<PBYTE>(current_version),&property_size,0)==CR_SUCCESS &&
                property_type==DEVPROP_TYPE_STRING && qualified_version[0] &&
                _wcsicmp(qualified_version,current_version)==0)return AdapterKind::DedicatedVirtual;
        }
        return AdapterKind::Unknown;
    }
    return is_pci?AdapterKind::PhysicalGpu:AdapterKind::Unknown;
}
AdapterKind adapter_kind(const wchar_t* interface_path) {
    DEVINST node=0;
    return interface_node(interface_path,node)?node_kind(node):AdapterKind::Unknown;
}
bool physical_monitor(const wchar_t* monitor_path) {
    DEVINST node=0,parent=0;
    return interface_node(monitor_path,node)&&CM_Get_Parent(&parent,node,0)==CR_SUCCESS&&
        node_kind(parent)==AdapterKind::PhysicalGpu;
}
bool enrolled_monitor(const wchar_t* monitor_path,wchar_t (&owner)[128],wchar_t (&model)[128]) {
    // An IddCx target can migrate from the root indirect adapter to the
    // render adapter, changing the CCD LUID, target ID and interface path.
    // Qualify the single present monitor directly under the exact enrolled
    // root device. The model hardware ID distinguishes replacement EDIDs.
    DEVINST monitor=0,parent=0;
    if(!interface_node(monitor_path,monitor)||CM_Get_Parent(&parent,monitor,0)!=CR_SUCCESS||
       node_kind(parent)!=AdapterKind::DedicatedVirtual)return false;
    constexpr GUID monitor_class{0x4d36e96e,0xe325,0x11ce,{0xbf,0xc1,0x08,0x00,0x2b,0xe1,0x03,0x18}};
    DEVINST child=0;
    if(CM_Get_Child(&child,parent,0)!=CR_SUCCESS)return false;
    unsigned monitors=0;bool present=false;
    for(unsigned n=0;n<128;++n){
        GUID cls{};DEVPROPTYPE type=0;ULONG size=sizeof(cls);
        if(CM_Get_DevNode_PropertyW(child,&DEVPKEY_Device_ClassGuid,&type,
            reinterpret_cast<PBYTE>(&cls),&size,0)==CR_SUCCESS&&type==DEVPROP_TYPE_GUID&&
            IsEqualGUID(cls,monitor_class)){
            ++monitors;present|=child==monitor;
        }
        DEVINST sibling=0;
        if(CM_Get_Sibling(&sibling,child,0)!=CR_SUCCESS)break;
        if(n==127)return false;
        child=sibling;
    }
    if(monitors!=1||!present||CM_Get_Device_IDW(parent,owner,_countof(owner),0)!=CR_SUCCESS)return false;
    wchar_t ids[1024]{};ULONG reg=0,size=sizeof(ids);
    if(CM_Get_DevNode_Registry_PropertyW(monitor,CM_DRP_HARDWAREID,&reg,ids,&size,0)!=CR_SUCCESS||
        reg!=REG_MULTI_SZ||size>sizeof(ids)||!ids[0]||!wmemchr(ids,0,_countof(ids))||
        wcslen(ids)>=_countof(model))return false;
    wcscpy_s(model,ids);
    return true;
}

bool known_dpi_build() {
    // These private device-info selectors are explicitly isolated. Do not
    // guess their ABI on unqualified Windows releases.
    using GetVersion=LONG(WINAPI*)(PRTL_OSVERSIONINFOW);
    auto module=GetModuleHandleW(L"ntdll.dll");
    if(!module)return false;
    auto fn=reinterpret_cast<GetVersion>(GetProcAddress(module,"RtlGetVersion"));
    if(!fn)return false;
    RTL_OSVERSIONINFOW version{};version.dwOSVersionInfoSize=sizeof(version);
    if(fn(&version)!=0 || version.dwMajorVersion!=10)return false;
    const DWORD b=version.dwBuildNumber;
    return (b>=19041 && b<=19045) || b==22000 || b==22621 || b==22631 || b==26100 || b==26200;
}
struct DpiGet { DISPLAYCONFIG_DEVICE_INFO_HEADER header; int32_t min_rel,cur_rel,max_rel; };
struct DpiSet { DISPLAYCONFIG_DEVICE_INFO_HEADER header; int32_t scale_rel; };
struct MonitorDpi { const wchar_t* source; UINT x=0,y=0; };
BOOL CALLBACK monitor_dpi(HMONITOR monitor,HDC,LPRECT,LPARAM param) {
    auto& d=*reinterpret_cast<MonitorDpi*>(param);
    MONITORINFOEXW info{};info.cbSize=sizeof(info);
    if(GetMonitorInfoW(monitor,&info) && _wcsicmp(info.szDevice,d.source)==0) {
        GetDpiForMonitor(monitor,MDT_EFFECTIVE_DPI,&d.x,&d.y);
        return FALSE;
    }
    return TRUE;
}
bool read_dpi(const DISPLAYCONFIG_PATH_SOURCE_INFO& source,const wchar_t* name,NrDisplayState& state,DpiGet* raw=nullptr) {
    MonitorDpi actual{name};
    EnumDisplayMonitors(nullptr,nullptr,monitor_dpi,reinterpret_cast<LPARAM>(&actual));
    if(actual.x)state.dpi_percent=static_cast<uint32_t>(std::lround(actual.x*100.0/96.0));
    if(!known_dpi_build() || !actual.x || actual.x!=actual.y)return false;
    DpiGet dpi{};
    dpi.header.type=static_cast<DISPLAYCONFIG_DEVICE_INFO_TYPE>(-3);
    dpi.header.size=sizeof(dpi);dpi.header.adapterId=source.adapterId;dpi.header.id=source.id;
    if(DisplayConfigGetDeviceInfo(&dpi.header)!=ERROR_SUCCESS)return false;
    if(dpi.min_rel>0 || dpi.min_rel< -static_cast<int>(ScaleCount-1) || dpi.max_rel<0 ||
        dpi.cur_rel<dpi.min_rel || dpi.cur_rel>dpi.max_rel ||
        dpi.max_rel-dpi.min_rel>=static_cast<int>(ScaleCount))return false;
    const auto index=static_cast<size_t>(dpi.cur_rel-dpi.min_rel);
    if(Scales[index]!=state.dpi_percent)return false; // custom scaling or incompatible ABI
    state.dpi_supported=1;
    state.dpi_min=Scales[0];
    state.dpi_max=Scales[dpi.max_rel-dpi.min_rel];
    if(raw)*raw=dpi;
    return true;
}

bool identify(const DISPLAYCONFIG_PATH_INFO& path,const Config& active,Target& out) {
    out={};out.path=path;auto& state=out.state;
    DISPLAYCONFIG_ADAPTER_NAME adapter{};
    adapter.header.type=DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME;
    adapter.header.size=sizeof(adapter);adapter.header.adapterId=path.targetInfo.adapterId;
    if(DisplayConfigGetDeviceInfo(&adapter.header)!=ERROR_SUCCESS || !adapter.adapterDevicePath[0])return false;
    DISPLAYCONFIG_TARGET_DEVICE_NAME target{};
    target.header.type=DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
    target.header.size=sizeof(target);target.header.adapterId=path.targetInfo.adapterId;target.header.id=path.targetInfo.id;
    if(DisplayConfigGetDeviceInfo(&target.header)!=ERROR_SUCCESS || !target.monitorDevicePath[0])return false;
    wcsncpy_s(state.adapter,adapter.adapterDevicePath,_TRUNCATE);
    wcsncpy_s(state.monitor,target.monitorDevicePath,_TRUNCATE);
    wcsncpy_s(state.name,target.monitorFriendlyDeviceName[0]?target.monitorFriendlyDeviceName:L"Display",_TRUNCATE);
    state.target_id=path.targetInfo.id;
    state.active=(path.flags&DISPLAYCONFIG_PATH_ACTIVE)?1u:0u;
    const auto tech=path.targetInfo.outputTechnology;
    const bool indirect=tech==DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED ||
        tech==DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_VIRTUAL;
    const auto kind=adapter_kind(adapter.adapterDevicePath);
    wchar_t owner[128]{},model[128]{};
    state.managed_virtual=enrolled_monitor(target.monitorDevicePath,owner,model)?1u:0u;
    if(state.managed_virtual){
        // Canonical local lease identity for a provisioned single-monitor
        // device. The live CCD path stays in Target::path for actual writes.
        wcscpy_s(state.adapter,owner);wcscpy_s(state.monitor,model);state.target_id=0;
    }
    if(!state.active) {
        // Only an available, independently provisioned virtual output may be
        // activated. No PnP enable, driver reload, or physical monitor disable.
        if(!state.managed_virtual || !path.targetInfo.targetAvailable)return false;
        if(std::any_of(active.paths.begin(),active.paths.end(),[&](const auto& p){
            return same_source(p.sourceInfo,path.sourceInfo);}))return false;
        state.mutable_mode=1;
        return true;
    }
    DISPLAYCONFIG_SOURCE_DEVICE_NAME source{};
    source.header.type=DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
    source.header.size=sizeof(source);source.header.adapterId=path.sourceInfo.adapterId;source.header.id=path.sourceInfo.id;
    if(DisplayConfigGetDeviceInfo(&source.header)!=ERROR_SUCCESS || !source.viewGdiDeviceName[0])return false;
    wcsncpy_s(state.source,source.viewGdiDeviceName,_TRUNCATE);
    DEVMODEW dm{};dm.dmSize=sizeof(dm);
    if(!EnumDisplaySettingsExW(state.source,ENUM_CURRENT_SETTINGS,&dm,0))return false;
    state.x=dm.dmPosition.x;state.y=dm.dmPosition.y;state.rotation=static_cast<uint32_t>(path.targetInfo.rotation);
    state.mode={dm.dmPelsWidth,dm.dmPelsHeight,(dm.dmDisplayFrequency>1?dm.dmDisplayFrequency:60u)*1000u};
    bool cloned=std::count_if(active.paths.begin(),active.paths.end(),[&](const auto& p){
        return same_source(p.sourceInfo,path.sourceInfo);})!=1;
    const bool allowed=state.managed_virtual || (kind==AdapterKind::PhysicalGpu && physical_monitor(target.monitorDevicePath) && !indirect && tech!=DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST);
    state.mutable_mode=allowed && !cloned && state.rotation==DISPLAYCONFIG_ROTATION_IDENTITY ? 1u:0u;
    read_dpi(path.sourceInfo,state.source,state);
    if(!state.mutable_mode){state.dpi_supported=state.dpi_min=state.dpi_max=0;}
    return true;
}

HRESULT collect(Config& active,std::vector<Target>& targets) {
    HRESULT hr=query(QDC_ONLY_ACTIVE_PATHS,active);if(FAILED(hr))return hr;
    targets.clear();
    for(const auto& path:active.paths) {
        Target item;
        if(identify(path,active,item))targets.push_back(item);
    }
    Config all;
    hr=query(QDC_ALL_PATHS,all);
    // Failure to enumerate inactive paths should not block physical viewing.
    if(SUCCEEDED(hr))for(const auto& path:all.paths) {
        if(path.flags&DISPLAYCONFIG_PATH_ACTIVE)continue;
        if(std::any_of(active.paths.begin(),active.paths.end(),[&](const auto& p){return same_target(p.targetInfo,path.targetInfo);}))continue;
        Target item;
        if(!identify(path,active,item))continue;
        if(std::none_of(targets.begin(),targets.end(),[&](const auto& p){return same_identity(p.state,item.state);}))
            targets.push_back(item);
    }
    return S_OK;
}

bool valid_expected(const NrDisplayState& s) {
    return s.adapter[0] && s.monitor[0] && wmemchr(s.adapter,0,_countof(s.adapter)) &&
        wmemchr(s.monitor,0,_countof(s.monitor)) && s.active<=1;
}

HRESULT find_target(const NrDisplayState& expected,Config& active,Target& found) {
    if(!valid_expected(expected))return E_INVALIDARG;
    std::vector<Target> targets;auto hr=collect(active,targets);if(FAILED(hr))return hr;
    auto item=std::find_if(targets.begin(),targets.end(),[&](const auto& t){return same_identity(t.state,expected);});
    if(item==targets.end() || !same_state(item->state,expected))return HRESULT_FROM_WIN32(ERROR_RETRY);
    found=*item;return S_OK;
}

HRESULT compact(Config& config) {
    auto old=std::move(config.modes);config.modes.clear();
    std::vector<UINT32> indices(old.size(),InvalidIndex);
    auto map=[&](UINT32& index) {
        if(index==InvalidIndex)return true;
        if(index>=old.size())return false;
        if(indices[index]==InvalidIndex){
            indices[index]=static_cast<UINT32>(config.modes.size());
            config.modes.push_back(old[index]);
        }
        index=indices[index];return true;
    };
    for(auto& p:config.paths)
        if(!map(p.sourceInfo.modeInfoIdx)||!map(p.targetInfo.modeInfoIdx))return E_UNEXPECTED;
    return S_OK;
}
HRESULT submit(Config& cfg,bool apply) {
    auto hr=compact(cfg);if(FAILED(hr))return hr;
    // Intentionally do not use SDC_ALLOW_CHANGES or SDC_SAVE_TO_DATABASE.
    // Windows must satisfy the supplied topology without changing other displays.
    UINT32 flags=SDC_USE_SUPPLIED_DISPLAY_CONFIG|SDC_VALIDATE;
    LONG rc=SetDisplayConfig(static_cast<UINT32>(cfg.paths.size()),cfg.paths.data(),
        static_cast<UINT32>(cfg.modes.size()),cfg.modes.data(),flags);
    if(rc!=ERROR_SUCCESS || !apply)return winerr(rc);
    flags=SDC_USE_SUPPLIED_DISPLAY_CONFIG|SDC_APPLY;
    return winerr(SetDisplayConfig(static_cast<UINT32>(cfg.paths.size()),cfg.paths.data(),
        static_cast<UINT32>(cfg.modes.size()),cfg.modes.data(),flags));
}

HRESULT configure(const NrDisplayState& expected,const NrMode& mode,int32_t x,int32_t y,bool enabled,bool apply) {
    Config active;Target found;
    HRESULT hr=find_target(expected,active,found);if(FAILED(hr))return hr;
    auto path_it=std::find_if(active.paths.begin(),active.paths.end(),[&](const auto& p){
        return same_target(p.targetInfo,found.path.targetInfo);});
    if(!enabled) {
        if(!found.state.active)return S_OK;
        if(!found.state.managed_virtual || active.paths.size()<=1 || path_it==active.paths.end())return E_ACCESSDENIED;
        // Disconnect only the independently enrolled target. In clone mode
        // its source is shared, so removing the target is safe; changing the
        // shared source's mode is not. Retain every other path and timing.
        active.paths.erase(path_it);
        return submit(active,apply);
    }
    if(!found.state.mutable_mode)return E_ACCESSDENIED;
    if(mode.width<320 || mode.height<200 || mode.width>8192 || mode.height>8192 ||
        (mode.width&1) || (mode.height&1) || mode.refresh_millihz<1000 || mode.refresh_millihz>240000 ||
        x< -262144 || y< -262144 || x>262144 || y>262144)return E_INVALIDARG;
    if(found.state.active && (x!=found.state.x || y!=found.state.y))return E_ACCESSDENIED;
    // Reject overlapping layouts instead of implicitly moving other monitors.
    for(const auto& p:active.paths) {
        if(same_target(p.targetInfo,found.path.targetInfo))continue;
        if(p.sourceInfo.modeInfoIdx>=active.modes.size())return E_UNEXPECTED;
        const auto& m=active.modes[p.sourceInfo.modeInfoIdx];
        if(m.infoType!=DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)return E_UNEXPECTED;
        const auto& s=m.sourceMode;
        if(int64_t(x)<int64_t(s.position.x)+s.width && int64_t(s.position.x)<int64_t(x)+mode.width &&
           int64_t(y)<int64_t(s.position.y)+s.height && int64_t(s.position.y)<int64_t(y)+mode.height)
            return HRESULT_FROM_WIN32(ERROR_BAD_CONFIGURATION);
    }
    if(found.state.active && same_mode(found.state.mode,mode))return S_OK;
    DISPLAYCONFIG_PATH_INFO* path=nullptr;
    if(found.state.active) {
        if(path_it==active.paths.end())return E_UNEXPECTED;
        path=&*path_it;
        if(path->sourceInfo.modeInfoIdx>=active.modes.size())return E_UNEXPECTED;
        auto& source=active.modes[path->sourceInfo.modeInfoIdx];
        if(source.infoType!=DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)return E_UNEXPECTED;
        source.sourceMode.width=mode.width;source.sourceMode.height=mode.height;
    } else {
        if(!found.state.managed_virtual)return E_ACCESSDENIED;
        auto p=found.path;
        p.flags=DISPLAYCONFIG_PATH_ACTIVE;
        p.sourceInfo.statusFlags=0;p.targetInfo.statusFlags=0;
        p.targetInfo.rotation=DISPLAYCONFIG_ROTATION_IDENTITY;
        p.targetInfo.scaling=DISPLAYCONFIG_SCALING_PREFERRED;
        DISPLAYCONFIG_MODE_INFO m{};
        m.infoType=DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
        m.adapterId=p.sourceInfo.adapterId;m.id=p.sourceInfo.id;
        m.sourceMode.width=mode.width;m.sourceMode.height=mode.height;
        m.sourceMode.pixelFormat=DISPLAYCONFIG_PIXELFORMAT_32BPP;
        m.sourceMode.position={x,y};
        p.sourceInfo.modeInfoIdx=static_cast<UINT32>(active.modes.size());
        active.modes.push_back(m);
        active.paths.push_back(p);path=&active.paths.back();
    }
    // Let CCD select a compatible signal timing for the exact supplied source mode
    // and requested refresh. Other source/target timings stay fully specified.
    path->targetInfo.modeInfoIdx=InvalidIndex;
    path->targetInfo.refreshRate.Numerator=mode.refresh_millihz;
    path->targetInfo.refreshRate.Denominator=1000;
    path->targetInfo.scanLineOrdering=DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    return submit(active,apply);
}

// Change the complete workspace in one CCD transaction. Only the enrolled
// virtual target may be connected/disconnected; all physical paths retain
// their mode, timing, rotation and relative position.
HRESULT workspace(const NrDisplayState& expected,const NrMode& mode,
    const NrDisplayState* before,const NrDisplayState* after,uint32_t count,bool enable,bool apply) {
    if(!count||count>16||!before||!after||!expected.managed_virtual||
       expected.active==(enable?1u:0u))return E_INVALIDARG;
    Config cfg;Target virtual_target;
    auto hr=find_target(expected,cfg,virtual_target);if(FAILED(hr))return hr;
    if(!virtual_target.state.mutable_mode||cfg.paths.size()!=count+(enable?0:1))return E_ACCESSDENIED;
    std::vector<Target> physical;
    for(const auto& path:cfg.paths){
        Target t;if(!identify(path,cfg,t))return E_ACCESSDENIED;
        if(!t.state.managed_virtual)physical.push_back(t);
    }
    if(physical.size()!=count)return E_ACCESSDENIED;
    int64_t dx=int64_t(after[0].x)-before[0].x,dy=int64_t(after[0].y)-before[0].y;
    unsigned primaries=0;
    for(uint32_t i=0;i<count;++i){
        const auto& b=before[i];const auto& a=after[i];
        if(!valid_expected(b)||!valid_expected(a)||!same_identity(b,a)||b.managed_virtual||
           !b.active||!a.active||!same_mode(b.mode,a.mode)||b.rotation!=a.rotation||
           int64_t(a.x)-b.x!=dx||int64_t(a.y)-b.y!=dy||
           a.x< -262144||a.y< -262144||a.x>262144||a.y>262144)return E_INVALIDARG;
        auto it=std::find_if(physical.begin(),physical.end(),[&](const auto& t){return same_state(t.state,b);});
        if(it==physical.end()||!it->state.mutable_mode||it->state.dpi_percent!=b.dpi_percent)return HRESULT_FROM_WIN32(ERROR_RETRY);
        auto index=it->path.sourceInfo.modeInfoIdx;
        if(index>=cfg.modes.size()||cfg.modes[index].infoType!=DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)return E_UNEXPECTED;
        cfg.modes[index].sourceMode.position={a.x,a.y};
        if(a.x==0&&a.y==0)++primaries;
        if(enable && int64_t(a.x)+a.mode.width>0)return E_INVALIDARG;
        physical.erase(it);
    }
    if(!physical.empty()||primaries!=(enable?0u:1u))return E_INVALIDARG;
    if(enable){
        if(mode.width<320||mode.height<200||mode.width>8192||mode.height>8192||
           (mode.width&1)||(mode.height&1)||mode.refresh_millihz<1000||mode.refresh_millihz>240000)return E_INVALIDARG;
        auto p=virtual_target.path;
        p.flags=DISPLAYCONFIG_PATH_ACTIVE;
        p.sourceInfo.statusFlags=0;p.targetInfo.statusFlags=0;
        p.targetInfo.rotation=DISPLAYCONFIG_ROTATION_IDENTITY;
        p.targetInfo.scaling=DISPLAYCONFIG_SCALING_PREFERRED;
        p.targetInfo.modeInfoIdx=InvalidIndex;
        p.targetInfo.refreshRate={mode.refresh_millihz,1000};
        p.targetInfo.scanLineOrdering=DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
        DISPLAYCONFIG_MODE_INFO m{};
        m.infoType=DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
        m.adapterId=p.sourceInfo.adapterId;m.id=p.sourceInfo.id;
        m.sourceMode.width=mode.width;m.sourceMode.height=mode.height;
        m.sourceMode.pixelFormat=DISPLAYCONFIG_PIXELFORMAT_32BPP;m.sourceMode.position={0,0};
        p.sourceInfo.modeInfoIdx=static_cast<UINT32>(cfg.modes.size());
        cfg.modes.push_back(m);cfg.paths.insert(cfg.paths.begin(),p);
    }else{
        auto it=std::find_if(cfg.paths.begin(),cfg.paths.end(),[&](const auto& p){return same_target(p.targetInfo,virtual_target.path.targetInfo);});
        if(it==cfg.paths.end())return E_UNEXPECTED;
        cfg.paths.erase(it);
        auto primary=std::find_if(cfg.paths.begin(),cfg.paths.end(),[&](const auto& p){
            const auto& s=cfg.modes[p.sourceInfo.modeInfoIdx].sourceMode;
            return s.position.x==0&&s.position.y==0;
        });
        if(primary==cfg.paths.end())return E_UNEXPECTED;
        std::rotate(cfg.paths.begin(),primary,primary+1);
    }
    return submit(cfg,apply);
}
}

struct NrTopology {std::vector<Target> targets;};

NR_API int32_t nr_topology_open(NrTopology** out) {
    if(!out)return E_POINTER;
    *out=nullptr;
    try {
        auto snapshot=std::make_unique<NrTopology>();Config active;
        auto hr=collect(active,snapshot->targets);if(FAILED(hr))return hr;
        *out=snapshot.release();return S_OK;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}
NR_API void nr_topology_close(NrTopology* snapshot){delete snapshot;}
NR_API uint32_t nr_topology_count(const NrTopology* snapshot){return snapshot?static_cast<uint32_t>(snapshot->targets.size()):0;}
NR_API int32_t nr_topology_get(const NrTopology* snapshot,uint32_t index,NrDisplayState* state) {
    if(!snapshot || !state || index>=snapshot->targets.size())return E_INVALIDARG;
    *state=snapshot->targets[index].state;return S_OK;
}
NR_API int32_t nr_display_configure(const NrDisplayState* expected,const NrMode* mode,int32_t x,int32_t y,
    uint32_t enabled,uint32_t apply) {
    if(!expected || !mode || enabled>1 || apply>1)return E_INVALIDARG;
    try{return configure(*expected,*mode,x,y,enabled!=0,apply!=0);}
    catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}
NR_API int32_t nr_display_workspace(const NrDisplayState* expected,const NrMode* mode,
    const NrDisplayState* before,const NrDisplayState* after,uint32_t count,uint32_t enable,uint32_t apply) {
    if(!expected||!mode||enable>1||apply>1)return E_INVALIDARG;
    try{return workspace(*expected,*mode,before,after,count,enable!=0,apply!=0);}
    catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}
NR_API int32_t nr_display_set_dpi(const NrDisplayState* expected,uint32_t percent) {
    if(!expected)return E_INVALIDARG;
    try{
        Config active;Target found;
        auto hr=find_target(*expected,active,found);if(FAILED(hr))return hr;
        if(!found.state.active || !found.state.mutable_mode || !found.state.dpi_supported ||
           found.state.dpi_percent!=expected->dpi_percent)return E_ACCESSDENIED;
        DpiGet dpi{};
        if(!read_dpi(found.path.sourceInfo,found.state.source,found.state,&dpi))return E_NOTIMPL;
        auto it=std::find(std::begin(Scales),std::end(Scales),percent);
        if(it==std::end(Scales) || percent>found.state.dpi_max)return E_INVALIDARG;
        if(percent==found.state.dpi_percent)return S_OK;
        DpiSet set{};set.header=dpi.header;set.header.type=static_cast<DISPLAYCONFIG_DEVICE_INFO_TYPE>(-4);
        set.header.size=sizeof(set);set.scale_rel=static_cast<int32_t>(it-std::begin(Scales))+dpi.min_rel;
        return winerr(DisplayConfigSetDeviceInfo(&set.header));
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}
