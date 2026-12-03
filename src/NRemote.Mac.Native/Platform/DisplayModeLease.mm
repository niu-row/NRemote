#import <ApplicationServices/ApplicationServices.h>
#import <CoreGraphics/CoreGraphics.h>
#import <Foundation/Foundation.h>
#include "../Interop/nremote_mac.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <tuple>

namespace {
bool safe_display(CGDirectDisplayID id) {
    // A multi-display or mirrored topology may be rearranged by Quartz.
    // Only advertise mode mutation when the complete topology is owned.
    CGDirectDisplayID active[2]{};uint32_t count=0;
    if(CGGetActiveDisplayList(2,active,&count)!=kCGErrorSuccess||count!=1||active[0]!=id||
        !CGDisplayIsMain(id)||CGDisplayIsInMirrorSet(id)||CGDisplayRotation(id)!=0)return false;
    auto b=CGDisplayBounds(id);
    if(b.origin.x!=0||b.origin.y!=0)return false;
    auto session=CGSessionCopyCurrentDictionary();if(!session)return false;
    bool ok=CFDictionaryGetValue(session,kCGSessionOnConsoleKey)==kCFBooleanTrue&&
        CFDictionaryGetValue(session,kCGSessionLoginDoneKey)==kCFBooleanTrue;
    CFRelease(session);return ok;
}
bool describe(CGDirectDisplayID id,CGDisplayModeRef mode,NrMacModeState& s) {
    if(!mode||!CGDisplayModeIsUsableForDesktopGUI(mode))return false;
    auto w=CGDisplayModeGetPixelWidth(mode),h=CGDisplayModeGetPixelHeight(mode);
    auto lw=CGDisplayModeGetWidth(mode),lh=CGDisplayModeGetHeight(mode);
    auto rate=CGDisplayModeGetRefreshRate(mode);
    if(w<320||h<200||w>8192||h>8192||!lw||!lh||lw>8192||lh>8192||
        (w&1)||(h&1)||!std::isfinite(rate)||rate<1||rate>240)return false;
    auto uuid=CGDisplayCreateUUIDFromDisplayID(id);if(!uuid)return false;
    auto str=CFUUIDCreateString(kCFAllocatorDefault,uuid);CFRelease(uuid);
    if(!str)return false;
    s={};s.id=id;s.mode_id=CGDisplayModeGetIODisplayModeID(mode);
    s.width=uint32_t(w);s.height=uint32_t(h);s.logical_width=uint32_t(lw);s.logical_height=uint32_t(lh);
    s.refresh_millihz=uint32_t(std::lround(rate*1000));
    bool ok=CFStringGetCString(str,s.uuid,sizeof(s.uuid),kCFStringEncodingASCII);
    CFRelease(str);return ok&&strlen(s.uuid)==36;
}
uint32_t scale_percent(const NrMacModeState& state){
    if(!state.logical_width||!state.logical_height)return 0;
    uint64_t w=uint64_t(state.width)*100,h=uint64_t(state.height)*100;
    if(w%state.logical_width||h%state.logical_height||
        w/state.logical_width!=h/state.logical_height)return 0;
    auto dpi=w/state.logical_width;
    return dpi>=100&&dpi<=500?uint32_t(dpi):0;
}
bool same_target(const NrMacModeState& a,const NrMacModeState& b) {
    return a.id==b.id&&strncmp(a.uuid,b.uuid,sizeof(a.uuid))==0;
}
bool same(const NrMacModeState& a,const NrMacModeState& b) {
    return same_target(a,b)&&a.mode_id==b.mode_id&&a.width==b.width&&a.height==b.height&&
        a.logical_width==b.logical_width&&a.logical_height==b.logical_height&&a.refresh_millihz==b.refresh_millihz;
}
CFArrayRef modes(CGDirectDisplayID id) {
    NSDictionary* options=@{(__bridge NSString*)kCGDisplayShowDuplicateLowResolutionModes:@YES};
    return CGDisplayCopyAllDisplayModes(id,(__bridge CFDictionaryRef)options);
}
CGDisplayModeRef find_mode(CFArrayRef list,const NrMacModeState& wanted) {
    if(!list)return nullptr;
    for(CFIndex i=0;i<CFArrayGetCount(list);++i){
        auto m=(CGDisplayModeRef)CFArrayGetValueAtIndex(list,i);NrMacModeState s{};
        if(describe(wanted.id,m,s)&&same(s,wanted))return m;
    }
    return nullptr;
}
bool current(CGDirectDisplayID id,NrMacModeState& state) {
    if(!safe_display(id))return false;
    auto mode=CGDisplayCopyDisplayMode(id);if(!mode)return false;
    bool ok=describe(id,mode,state);CGDisplayModeRelease(mode);
    if(!ok)return false;
    auto b=CGDisplayBounds(id);
    return b.size.width==state.logical_width&&b.size.height==state.logical_height;
}
}
int32_t nr_mac_display_mode_state(uint32_t id,NrMacModeState* state) {
    if(!state)return -1;
    @autoreleasepool {return current(id,*state)?0:-2;}
}
int32_t nr_mac_display_scale_modes(uint32_t id,NrMacModeState* items,uint32_t capacity,uint32_t* count){
    if(!items||!count||!capacity||capacity>2048)return -1;
    *count=0;
    @autoreleasepool {
        NrMacModeState before{};
        if(!current(id,before))return -2;
        auto list=modes(id);if(!list)return -3;
        if(!find_mode(list,before)){CFRelease(list);return -4;}
        for(CFIndex i=0;i<CFArrayGetCount(list)&&*count<capacity;++i){
            auto mode=(CGDisplayModeRef)CFArrayGetValueAtIndex(list,i);NrMacModeState state{};
            // Scale changes do not authorize refresh-rate changes.
            if(!describe(id,mode,state)||!scale_percent(state)||
                state.refresh_millihz!=before.refresh_millihz)continue;
            items[(*count)++]=state;
        }
        CFRelease(list);return 0;
    }
}
int32_t nr_mac_display_mode_plan(uint32_t id,uint32_t width,uint32_t height,uint32_t rate,uint32_t dpi_percent,NrMacModeState* before,NrMacModeState* target) {
    if(!before||!target)return -1;
    @autoreleasepool {
        if(!current(id,*before))return -2;
        auto list=modes(id);if(!list)return -3;
        // Original mode must be selectable from the same public mode list.
        if(!find_mode(list,*before)){CFRelease(list);return -4;}
        bool found=false;
        double scale=double(before->width)/before->logical_width;
        double best=std::numeric_limits<double>::infinity();
        for(CFIndex i=0;i<CFArrayGetCount(list);++i){
            auto m=(CGDisplayModeRef)CFArrayGetValueAtIndex(list,i);NrMacModeState s{};
            if(!describe(id,m,s)||s.width!=width||s.height!=height||
                (dpi_percent?scale_percent(s)!=dpi_percent:
                    (uint64_t(s.width)*before->logical_width!=uint64_t(before->width)*s.logical_width||
                     uint64_t(s.height)*before->logical_height!=uint64_t(before->height)*s.logical_height))||
                std::abs(int64_t(s.refresh_millihz)-rate)>(dpi_percent?0:1000))continue;
            // Prefer the current exact mode, then keep the existing Retina scale.
            double score=same(s,*before)?-1.0:std::abs(double(s.width)/s.logical_width-scale)*100000+
                std::abs(int64_t(s.refresh_millihz)-rate);
            if(!found||score<best||(score==best&&s.mode_id<target->mode_id)){*target=s;best=score;found=true;}
        }
        CFRelease(list);return found?0:-5;
    }
}
int32_t nr_mac_display_mode_configure(const NrMacModeState* expected,const NrMacModeState* target,uint32_t validate_only) {
    if(!expected||!target||validate_only>1||!same_target(*expected,*target))return -1;
    @autoreleasepool {
        NrMacModeState before{};
        if(!current(expected->id,before)||!same(before,*expected))return -2;
        auto list=modes(expected->id);if(!list)return -3;
        auto original=find_mode(list,*expected),next=find_mode(list,*target);
        if(!original||!next){CFRelease(list);return -4;}
        if(same(*expected,*target)){CFRelease(list);return 0;}
        CGDisplayConfigRef config=nullptr;
        auto result=CGBeginDisplayConfiguration(&config);
        if(result!=kCGErrorSuccess){CFRelease(list);return result;}
        result=CGConfigureDisplayWithDisplayMode(config,expected->id,next,nullptr);
        // Recheck the exact current mode before committing. No global settings
        // or permanent display preferences are written.
        NrMacModeState verify{};
        if(result==kCGErrorSuccess&&(!current(expected->id,verify)||!same(verify,*expected)))result=kCGErrorCannotComplete;
        if(result!=kCGErrorSuccess||validate_only){
            auto cancelled=CGCancelDisplayConfiguration(config);
            CFRelease(list);return result!=kCGErrorSuccess?result:cancelled;
        }
        result=CGCompleteDisplayConfiguration(config,kCGConfigureForSession);
        CFRelease(list);return result;
    }
}
