#import <ApplicationServices/ApplicationServices.h>
#include "../Platform/Display.h"
#include "KeyMap.h"
#include <array>
#include <memory>
#include <cmath>
#include <CoreGraphics/CGSession.h>

struct NrMacInput {
    NrMacDisplay display{};
    std::array<bool,256> keys{};
    std::array<bool,6> buttons{};
    CGPoint point{};
    bool positioned=false;
};
namespace {
bool active_console(){
    auto session=CGSessionCopyCurrentDictionary();if(!session)return false;
    bool ok=CFDictionaryGetValue(session,kCGSessionOnConsoleKey)==kCFBooleanTrue&&CFDictionaryGetValue(session,kCGSessionLoginDoneKey)==kCFBooleanTrue;
    CFRelease(session);return ok;
}
bool inside(const NrMacInput& lease,int32_t x,int32_t y) {
    auto& d=lease.display;
    return x>=d.x&&y>=d.y&&int64_t(x)<int64_t(d.x)+d.width&&int64_t(y)<int64_t(d.y)+d.height;
}
bool post(CGEventRef event) {
    if(!event)return false;
    CGEventPost(kCGHIDEventTap,event);CFRelease(event);return true;
}
CGMouseButton mouse_button(uint32_t b) {return b==1?kCGMouseButtonLeft:b==2?kCGMouseButtonRight:CGMouseButton(b-1);}
CGEventType button_type(uint32_t b,bool down) {
    if(b==1)return down?kCGEventLeftMouseDown:kCGEventLeftMouseUp;
    if(b==2)return down?kCGEventRightMouseDown:kCGEventRightMouseUp;
    return down?kCGEventOtherMouseDown:kCGEventOtherMouseUp;
}
CGEventFlags flags(const NrMacInput& l) {
    CGEventFlags f=0;
    if(l.keys[0x2a]||l.keys[0x36])f|=kCGEventFlagMaskShift;
    if(l.keys[0x1d]||l.keys[0x9d])f|=kCGEventFlagMaskControl;
    if(l.keys[0x38]||l.keys[0xb8])f|=kCGEventFlagMaskAlternate;
    if(l.keys[0xdb]||l.keys[0xdc])f|=kCGEventFlagMaskCommand;
    return f;
}
bool key_event(NrMacInput& l,uint8_t scan,bool down) {
    auto mac=nr::ToMac(scan);if(!mac)return false;
    auto event=CGEventCreateKeyboardEvent(nullptr,*mac,down);
    if(!event)return false;
    l.keys[scan]=down;
    CGEventSetFlags(event,flags(l));
    return post(event);
}
bool button_event(NrMacInput& l,uint32_t b,bool down) {
    auto event=CGEventCreateMouseEvent(nullptr,button_type(b,down),l.point,mouse_button(b));
    if(event)CGEventSetFlags(event,flags(l));
    if(!post(event))return false;l.buttons[b]=down;return true;
}
void release(NrMacInput& l) {
    for(uint32_t i=0;i<l.keys.size();++i)if(l.keys[i])key_event(l,uint8_t(i),false);
    for(uint32_t i=1;i<l.buttons.size();++i)if(l.buttons[i])button_event(l,i,false);
    l.positioned=false;
}
}
int32_t nr_mac_input_open(const NrMacDisplay* display,NrMacInput** out) {
    if(!out||!display)return -1;*out=nullptr;
    if(!(nr_mac_permissions()&2)||!active_console()||!nr_same_display(*display))return -2;
    try{auto l=std::make_unique<NrMacInput>();l->display=*display;*out=l.release();return 0;}catch(...){return -3;}
}
int32_t nr_mac_input_send(NrMacInput* l,const NrMacInputEvent* input,uint32_t count) {
    if(!l||!input||!count||count>64)return -1;
    if(!(nr_mac_permissions()&2)||!active_console()||!nr_same_display(l->display)){release(*l);return -2;}
    for(uint32_t i=0;i<count;++i){
        auto& e=input[i];
        bool valid=e.down<=1&&e.extended<=1;
        switch(e.kind){
            case 1:valid=valid&&inside(*l,e.x,e.y);break;
            case 2:valid=valid&&e.code>=1&&e.code<=5;break;
            case 3:valid=valid&&e.wheel>=-1200&&e.wheel<=1200&&e.wheel!=0;break;
            case 4:valid=valid&&e.code>=1&&e.code<=127;break;
            case 5:break;
            default:valid=false;
        }
        if(!valid){release(*l);return -1;}
    }
    for(uint32_t i=0;i<count;++i){
        auto& e=input[i];bool ok=true;
        switch(e.kind){
            case 1:{
                auto& d=l->display;
                l->point=CGPointMake(d.logical_x+(e.x-d.x)*d.logical_width/d.width,d.logical_y+(e.y-d.y)*d.logical_height/d.height);
                auto type=l->buttons[1]?kCGEventLeftMouseDragged:l->buttons[2]?kCGEventRightMouseDragged:
                    (l->buttons[3]||l->buttons[4]||l->buttons[5])?kCGEventOtherMouseDragged:kCGEventMouseMoved;
                uint32_t b=l->buttons[1]?1:l->buttons[2]?2:l->buttons[3]?3:l->buttons[4]?4:l->buttons[5]?5:1;
                auto event=CGEventCreateMouseEvent(nullptr,type,l->point,mouse_button(b));
                if(event)CGEventSetFlags(event,flags(*l));
                ok=post(event);l->positioned=ok;break;
            }
            case 2:
                if(e.down&&!l->positioned)ok=false;
                else if(l->buttons[e.code]!=(e.down!=0))ok=button_event(*l,e.code,e.down!=0);
                break;
            case 3:{
                if(!l->positioned){ok=false;break;}
                auto event=CGEventCreateScrollWheelEvent(nullptr,kCGScrollEventUnitLine,1,
                    int32_t(std::round(e.wheel/120.0*3)));
                if(event){CGEventSetLocation(event,l->point);CGEventSetFlags(event,flags(*l));}
                ok=post(event);break;
            }
            case 4:{
                auto scan=uint8_t(e.code|(e.extended?128:0));
                if(nr::ToMac(scan)&&(e.down||l->keys[scan]))ok=key_event(*l,scan,e.down!=0);
                break;
            }
            case 5:release(*l);break;
        }
        if(!ok){release(*l);return -3;}
    }
    return 0;
}
void nr_mac_input_close(NrMacInput* l){if(l){release(*l);delete l;}}
