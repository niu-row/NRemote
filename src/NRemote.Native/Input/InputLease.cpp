#include "../Interop/nremote_native.h"
#include <Windows.h>
#include <array>
#include <string>
#include <memory>
#include <algorithm>
#include <new>
#include <vector>
#include <cstring>
#include <chrono>

struct NrInputLease {
    std::wstring display;
    int32_t x=0,y=0;
    uint32_t width=0,height=0;
    DWORD orientation=0;
    std::array<bool,256> keys{};
    std::array<bool,6> buttons{};
    bool pointer_valid=false;
    POINT pointer{};
    HCURSOR cursor_handle=nullptr;
    uint64_t cursor_serial=0,next_serial=0;
    uint32_t cursor_width=0,cursor_height=0,hotspot_x=0,hotspot_y=0;
    std::vector<uint8_t> cursor_rgba;
    std::chrono::steady_clock::time_point cursor_check{};

};

namespace {
struct PhysicalDpiContext {
    DPI_AWARENESS_CONTEXT previous=SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    ~PhysicalDpiContext(){if(previous)SetThreadDpiAwarenessContext(previous);}
};
bool default_desktop() {
    HDESK desktop=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS);
    if(!desktop)return false;
    wchar_t name[128]{};
    DWORD required=0;
    BOOL ok=GetUserObjectInformationW(desktop,UOI_NAME,name,sizeof(name),&required);
    CloseDesktop(desktop);
    if(!ok || _wcsicmp(name,L"Default")!=0)return false;
    HDESK thread=GetThreadDesktop(GetCurrentThreadId());
    wchar_t current[128]{};
    return thread && GetUserObjectInformationW(thread,UOI_NAME,current,sizeof(current),&required) &&
        _wcsicmp(name,current)==0;
}
bool inside(const NrInputLease& lease,int32_t x,int32_t y) {
    return x>=lease.x && y>=lease.y && int64_t(x)<int64_t(lease.x)+lease.width &&
        int64_t(y)<int64_t(lease.y)+lease.height;
}
bool mode_matches(const NrInputLease& lease) {
    DEVMODEW dm{};dm.dmSize=sizeof(dm);
    return EnumDisplaySettingsExW(lease.display.c_str(),ENUM_CURRENT_SETTINGS,&dm,0) &&
        dm.dmPosition.x==lease.x && dm.dmPosition.y==lease.y && dm.dmPelsWidth==lease.width &&
        dm.dmPelsHeight==lease.height && dm.dmDisplayOrientation==lease.orientation;
}
HRESULT inject(INPUT& input) {
    if(SendInput(1,&input,sizeof(input))==1)return S_OK;
    DWORD error=GetLastError();
    return error?HRESULT_FROM_WIN32(error):E_ACCESSDENIED;
}
HRESULT make_button(uint32_t code,bool down,INPUT& input) {
    input={};input.type=INPUT_MOUSE;
    switch(code){
        case 1:input.mi.dwFlags=down?MOUSEEVENTF_LEFTDOWN:MOUSEEVENTF_LEFTUP;break;
        case 2:input.mi.dwFlags=down?MOUSEEVENTF_RIGHTDOWN:MOUSEEVENTF_RIGHTUP;break;
        case 3:input.mi.dwFlags=down?MOUSEEVENTF_MIDDLEDOWN:MOUSEEVENTF_MIDDLEUP;break;
        case 4:case 5:input.mi.dwFlags=down?MOUSEEVENTF_XDOWN:MOUSEEVENTF_XUP;
            input.mi.mouseData=code==4?XBUTTON1:XBUTTON2;break;
        default:return E_INVALIDARG;
    }
    return S_OK;
}
HRESULT button(uint32_t code,bool down) {
    INPUT input{};
    auto hr=make_button(code,down,input);
    return FAILED(hr)?hr:inject(input);
}
HRESULT key(uint32_t scan,bool extended,bool down) {
    INPUT input{};input.type=INPUT_KEYBOARD;input.ki.wScan=static_cast<WORD>(scan);
    input.ki.dwFlags=KEYEVENTF_SCANCODE|(extended?KEYEVENTF_EXTENDEDKEY:0)|(down?0:KEYEVENTF_KEYUP);
    return inject(input);
}
void release_keys(NrInputLease& lease) noexcept {
    for(size_t i=0;i<lease.keys.size();++i)if(lease.keys[i]){
        key(static_cast<uint32_t>(i&127),i>=128,false);lease.keys[i]=false;
    }
}
void release_all(NrInputLease& lease) noexcept {
    // Only release input states introduced by this lease; never synthesize arbitrary downs.
    release_keys(lease);
    for(uint32_t i=1;i<lease.buttons.size();++i)if(lease.buttons[i]){
        button(i,false);lease.buttons[i]=false;
    }
    lease.pointer_valid=false;
}
HRESULT make_move(const NrInputLease& lease,int32_t x,int32_t y,INPUT& input) {
    if(!inside(lease,x,y))return E_INVALIDARG;
    int vx=GetSystemMetrics(SM_XVIRTUALSCREEN),vy=GetSystemMetrics(SM_YVIRTUALSCREEN);
    int vw=GetSystemMetrics(SM_CXVIRTUALSCREEN),vh=GetSystemMetrics(SM_CYVIRTUALSCREEN);
    if(vw<2 || vh<2 || vw>65536 || vh>65536 || x<vx || y<vy || int64_t(x)>=int64_t(vx)+vw || int64_t(y)>=int64_t(vy)+vh)
        return E_INVALIDARG;
    RECT clip{};
    if(!GetClipCursor(&clip)||x<clip.left||x>=clip.right||y<clip.top||y>=clip.bottom)
        return E_ACCESSDENIED;
    input={};input.type=INPUT_MOUSE;
    // Windows maps a normalized absolute value to floor(value*extent/65536).
    // Select the center of the requested physical pixel's interval, not the
    // interpolated endpoint. This also keeps edge pixels inside their monitor.
    input.mi.dx=static_cast<LONG>(((int64_t(x-vx)*2+1)*65536)/(int64_t(vw)*2));
    input.mi.dy=static_cast<LONG>(((int64_t(y-vy)*2+1)*65536)/(int64_t(vh)*2));
    input.mi.dwFlags=MOUSEEVENTF_MOVE|MOUSEEVENTF_ABSOLUTE|MOUSEEVENTF_VIRTUALDESK;
    return S_OK;
}
HRESULT move(NrInputLease& lease,int32_t x,int32_t y) {
    INPUT input{};
    auto hr=make_move(lease,x,y,input);
    if(SUCCEEDED(hr))hr=inject(input);
    lease.pointer_valid=SUCCEEDED(hr);
    if(lease.pointer_valid)lease.pointer={x,y};
    return hr;
}
HRESULT inject_at_pointer(NrInputLease& lease,INPUT action) {
    if(!lease.pointer_valid)return E_ACCESSDENIED;
    INPUT input[2]{};
    auto hr=make_move(lease,lease.pointer.x,lease.pointer.y,input[0]);
    if(FAILED(hr))return hr;
    input[1]=action;
    // SendInput queues events asynchronously. Checking GetCursorPos immediately
    // after a move races the system input queue, especially across monitors.
    // Insert the approved physical position and action in one ordered sequence.
    if(SendInput(2,input,sizeof(INPUT))==2)return S_OK;
    DWORD error=GetLastError();
    return error?HRESULT_FROM_WIN32(error):E_ACCESSDENIED;
}
// Render onto black and white and recover a straight-alpha image. This
// handles both alpha colour cursors and legacy AND/XOR masks without ever
// reading desktop content. Inverting XOR pixels use a visible approximation.
bool read_shape(NrInputLease& lease,HCURSOR cursor) {
    ICONINFO icon{};
    if(!cursor||!GetIconInfo(cursor,&icon))return false;
    struct Bitmaps {ICONINFO& i;~Bitmaps(){if(i.hbmColor)DeleteObject(i.hbmColor);if(i.hbmMask)DeleteObject(i.hbmMask);}} bitmaps{icon};
    BITMAP bm{};
    if(!GetObjectW(icon.hbmColor?icon.hbmColor:icon.hbmMask,sizeof(bm),&bm))return false;
    int width=bm.bmWidth,height=icon.hbmColor?bm.bmHeight:bm.bmHeight/2;
    if(width<1||height<1||width>128||height>128||icon.xHotspot>=uint32_t(width)||icon.yHotspot>=uint32_t(height))return false;
    struct GdiSurface {
        HDC dc=CreateCompatibleDC(nullptr);HBITMAP bitmap=nullptr;HGDIOBJ previous=nullptr;void* pixels=nullptr;
        ~GdiSurface(){if(previous&&previous!=HGDI_ERROR)SelectObject(dc,previous);if(bitmap)DeleteObject(bitmap);if(dc)DeleteDC(dc);}
        bool Init(int w,int h){
            BITMAPINFO bi{};bi.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
            bi.bmiHeader.biWidth=w;bi.bmiHeader.biHeight=-h;bi.bmiHeader.biPlanes=1;
            bi.bmiHeader.biBitCount=32;bi.bmiHeader.biCompression=BI_RGB;
            if(!dc)return false;
            bitmap=CreateDIBSection(dc,&bi,DIB_RGB_COLORS,&pixels,nullptr,0);
            if(!bitmap||!pixels)return false;
            previous=SelectObject(dc,bitmap);return previous&&previous!=HGDI_ERROR;
        }
    } surface;
    if(!surface.Init(width,height))return false;
    size_t count=size_t(width)*height;
    std::vector<uint32_t> black(count),white(count);
    auto draw=[&](uint8_t background,std::vector<uint32_t>& result){
        memset(surface.pixels,background,count*4);
        if(!DrawIconEx(surface.dc,0,0,cursor,width,height,0,nullptr,DI_NORMAL))return false;
        GdiFlush();memcpy(result.data(),surface.pixels,count*4);return true;
    };
    if(!draw(0,black)||!draw(255,white))return false;
    std::vector<uint8_t> rgba(count*4);
    for(size_t i=0;i<count;++i){
        int b[3]={int((black[i]>>16)&255),int((black[i]>>8)&255),int(black[i]&255)};
        int w[3]={int((white[i]>>16)&255),int((white[i]>>8)&255),int(white[i]&255)};
        int a=255-std::clamp((w[0]-b[0]+w[1]-b[1]+w[2]-b[2]+1)/3,0,255);
        for(unsigned c=0;c<3;++c)rgba[4*i+c]=uint8_t(a?std::clamp((b[c]*255+a/2)/a,0,255):0);
        rgba[4*i+3]=uint8_t(a);
    }
    if(!lease.cursor_serial||lease.cursor_width!=uint32_t(width)||lease.cursor_height!=uint32_t(height)||
        lease.hotspot_x!=icon.xHotspot||lease.hotspot_y!=icon.yHotspot||lease.cursor_rgba!=rgba){
        lease.cursor_width=width;lease.cursor_height=height;lease.hotspot_x=icon.xHotspot;lease.hotspot_y=icon.yHotspot;
        lease.cursor_rgba=std::move(rgba);lease.cursor_serial=++lease.next_serial;
    }
    return true;
}
bool keyboard_allowed(const NrInputLease& lease) {
    const HWND window=GetForegroundWindow();
    if(!window||IsIconic(window))return false;
    const HMONITOR monitor=MonitorFromWindow(window,MONITOR_DEFAULTTONULL);
    MONITORINFOEXW info{};info.cbSize=sizeof(info);
    return monitor&&GetMonitorInfoW(monitor,&info)&&_wcsicmp(info.szDevice,lease.display.c_str())==0;
}
}

NR_API int32_t nr_input_open(const wchar_t* display,int32_t x,int32_t y,uint32_t width,uint32_t height,NrInputLease** out) {
    if(!display || !out || width<32 || height<32 || width>16384 || height>16384)return E_INVALIDARG;
    *out=nullptr;
    PhysicalDpiContext dpi;
    try {
        auto lease=std::make_unique<NrInputLease>();lease->display=display;lease->x=x;lease->y=y;
        lease->width=width;lease->height=height;
        DEVMODEW dm{};dm.dmSize=sizeof(dm);
        if(!EnumDisplaySettingsExW(display,ENUM_CURRENT_SETTINGS,&dm,0))return E_INVALIDARG;
        lease->orientation=dm.dmDisplayOrientation;
        if(!mode_matches(*lease) || !default_desktop())return E_ACCESSDENIED;
        *out=lease.release();return S_OK;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}

NR_API int32_t nr_input_send(NrInputLease* lease,const NrInputEvent* events,uint32_t count) {
    if(!lease || !events || !count || count>64)return E_INVALIDARG;
    PhysicalDpiContext dpi;
    if(!default_desktop() || !mode_matches(*lease)){release_all(*lease);return E_ACCESSDENIED;}
    // Validate the entire batch before the first side effect.
    for(uint32_t i=0;i<count;++i){
        const auto& e=events[i];
        bool valid=e.down<=1 && e.extended<=1;
        switch(e.kind){
            case 1:valid=valid&&inside(*lease,e.x,e.y);break;
            case 2:valid=valid&&e.code>=1&&e.code<=5;break;
            case 3:valid=valid&&e.wheel>=-1200&&e.wheel<=1200&&e.wheel!=0;break;
            case 4:valid=valid&&e.code>=1&&e.code<=127;break;
            case 5:break;
            default:valid=false;
        }
        if(!valid){release_all(*lease);return E_INVALIDARG;}
    }
    for(uint32_t i=0;i<count;++i){
        const auto& e=events[i];HRESULT hr=S_OK;
        switch(e.kind){
            case 1:hr=move(*lease,e.x,e.y);break;
            case 2:
                if(lease->buttons[e.code]!=(e.down!=0)){
                    INPUT input{};hr=make_button(e.code,e.down!=0,input);
                    if(SUCCEEDED(hr))hr=e.down?inject_at_pointer(*lease,input):inject(input);
                    if(SUCCEEDED(hr))lease->buttons[e.code]=e.down!=0;
                }
                break;
            case 3:{
                INPUT input{};input.type=INPUT_MOUSE;input.mi.dwFlags=MOUSEEVENTF_WHEEL;
                input.mi.mouseData=static_cast<DWORD>(e.wheel);hr=inject_at_pointer(*lease,input);break;
            }
            case 4:{
                const auto index=e.code+(e.extended?128u:0u);
                // Keyboard input is system-wide. Do not type into a window
                // on another monitor (including a physical primary while
                // using a super screen). Releasing our held keys is always
                // allowed. The peer can click/focus its selected monitor
                // again without losing the video session.
                if(e.down && !keyboard_allowed(*lease)){release_keys(*lease);break;}
                if(e.down || lease->keys[index]){
                    hr=key(e.code,e.extended!=0,e.down!=0);
                    if(SUCCEEDED(hr))lease->keys[index]=e.down!=0;
                }
                break;
            }
            case 5:release_all(*lease);break;
        }
        if(FAILED(hr)){release_all(*lease);return hr;}
    }
    return S_OK;
}
NR_API void nr_input_close(NrInputLease* lease) {
    if(lease){release_all(*lease);delete lease;}
}

NR_API int32_t nr_input_cursor(NrInputLease* lease,uint64_t known,NrCursorState* state,uint8_t* rgba,uint32_t capacity) {
    if(!lease||!state||!rgba||capacity<128u*128u*4u)return E_INVALIDARG;
    *state={};
    PhysicalDpiContext dpi;
    try{
        if(!default_desktop()||!mode_matches(*lease))return E_ACCESSDENIED;
        CURSORINFO info{};info.cbSize=sizeof(info);
        if(!GetCursorInfo(&info))return E_FAIL;
        state->visible=(info.flags&CURSOR_SHOWING)?1u:0u;
        if(!inside(*lease,info.ptScreenPos.x,info.ptScreenPos.y)){
            // Do not disclose a cursor belonging to an unshared monitor.
            state->visible=1;return S_OK;
        }
        state->on_display=1;state->x=info.ptScreenPos.x-lease->x;state->y=info.ptScreenPos.y-lease->y;
        if(!state->visible)return S_OK;
        const auto now=std::chrono::steady_clock::now();
        if(info.hCursor!=lease->cursor_handle||now-lease->cursor_check>std::chrono::milliseconds(500)){
            lease->cursor_check=now;lease->cursor_handle=info.hCursor;
            if(!read_shape(*lease,info.hCursor)){lease->cursor_serial=0;lease->cursor_rgba.clear();}
        }
        if(!lease->cursor_serial)return S_OK;
        state->shape=lease->cursor_serial;state->width=lease->cursor_width;state->height=lease->cursor_height;
        state->hotspot_x=lease->hotspot_x;state->hotspot_y=lease->hotspot_y;
        if(known!=state->shape){
            state->written=static_cast<uint32_t>(lease->cursor_rgba.size());
            memcpy(rgba,lease->cursor_rgba.data(),state->written);
        }
        return S_OK;
    }catch(const std::bad_alloc&){return E_OUTOFMEMORY;}catch(...){return E_FAIL;}
}
