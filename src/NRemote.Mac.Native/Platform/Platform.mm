#import <AppKit/AppKit.h>
#import <Security/Security.h>
#import <ApplicationServices/ApplicationServices.h>
#import <CoreGraphics/CoreGraphics.h>
#include "Display.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <vector>
#include <set>
#include <tuple>

namespace {
constexpr uint32_t MaxDisplays=32;
uint32_t refresh(CGDisplayModeRef mode) {
    auto rate=CGDisplayModeGetRefreshRate(mode);
    return rate>0 && rate<=1000 ? uint32_t(std::lround(rate*1000)) : 60000u;
}
// The existing identity is stored in the file-based login keychain, whose
// ACL prompts are not reliably governed by data-protection LAContext.
// Only identity initialization uses this scoped, process-local setting.
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
class KeychainInteraction final {
    Boolean previous_=true;
    bool restore_=false;
public:
    OSStatus status=errSecSuccess;
    explicit KeychainInteraction(bool interactive){
        if(interactive)return;
        status=SecKeychainGetUserInteractionAllowed(&previous_);
        if(status==errSecSuccess&&previous_){
            status=SecKeychainSetUserInteractionAllowed(false);
            restore_=status==errSecSuccess;
        }
    }
    ~KeychainInteraction(){if(restore_)SecKeychainSetUserInteractionAllowed(previous_);}
};
#pragma clang diagnostic pop
NSDictionary* identity_query() {
    return @{(__bridge id)kSecClass:(__bridge id)kSecClassGenericPassword,
             (__bridge id)kSecAttrService:@"org.nremote.device.identity",
             (__bridge id)kSecAttrAccount:@"pfx-v1",
             (__bridge id)kSecAttrSynchronizable:@NO};
}
}
bool nr_read_display(CGDirectDisplayID id,NrMacDisplay& out) {
    if(!CGDisplayIsActive(id))return false;
    auto mode=CGDisplayCopyDisplayMode(id);
    if(!mode)return false;
    auto bounds=CGDisplayBounds(id);
    auto width=CGDisplayModeGetPixelWidth(mode),height=CGDisplayModeGetPixelHeight(mode);
    if(width<32||height<32||width>8192||height>8192||bounds.size.width<=0||bounds.size.height<=0) {
        CGDisplayModeRelease(mode);return false;
    }
    auto scale=double(width)/bounds.size.width;
    out={};out.id=id;out.width=uint32_t(width);out.height=uint32_t(height);
    out.refresh_millihz=refresh(mode);out.primary=CGDisplayIsMain(id);
    out.logical_x=bounds.origin.x;out.logical_y=bounds.origin.y;
    out.logical_width=bounds.size.width;out.logical_height=bounds.size.height;
    out.x=int32_t(std::lround(bounds.origin.x*scale));out.y=int32_t(std::lround(bounds.origin.y*double(height)/bounds.size.height));
    out.dpi=uint32_t(std::clamp(std::lround(scale*96),48l,960l));
    snprintf(out.name,sizeof(out.name),CGDisplayIsBuiltin(id)?"Built-in display %u":"Display %u",id);
    CGDisplayModeRelease(mode);return true;
}
bool nr_same_display(const NrMacDisplay& expected) {
    NrMacDisplay current{};
    return nr_read_display(expected.id,current)&&current.width==expected.width&&current.height==expected.height&&
        current.x==expected.x&&current.y==expected.y&&current.refresh_millihz==expected.refresh_millihz&&
        current.dpi==expected.dpi&&current.primary==expected.primary&&current.logical_x==expected.logical_x&&
        current.logical_y==expected.logical_y&&current.logical_width==expected.logical_width&&current.logical_height==expected.logical_height;
}
int32_t nr_mac_displays(NrMacDisplay* items,uint32_t capacity,uint32_t* count) {
    if(!items||!count||capacity==0||capacity>MaxDisplays)return -1;
    CGDirectDisplayID ids[MaxDisplays]{};
    uint32_t found=0;
    if(CGGetActiveDisplayList(MaxDisplays,ids,&found)!=kCGErrorSuccess)return -2;
    *count=0;
    for(uint32_t i=0;i<found&&*count<capacity;++i)if(nr_read_display(ids[i],items[*count]))++*count;
    return 0;
}
int32_t nr_mac_modes(uint32_t id,NrMacMode* items,uint32_t capacity,uint32_t* count) {
    if(!items||!count||!capacity||capacity>2048||!CGDisplayIsActive(id))return -1;
    NSDictionary* options=@{(__bridge NSString*)kCGDisplayShowDuplicateLowResolutionModes:@YES};
    CFArrayRef modes=CGDisplayCopyAllDisplayModes(id,(__bridge CFDictionaryRef)options);
    if(!modes)return -2;
    *count=0;
    auto current=CGDisplayCopyDisplayMode(id);
    if(!current){CFRelease(modes);return -3;}
    auto cw=CGDisplayModeGetPixelWidth(current),ch=CGDisplayModeGetPixelHeight(current);
    auto clw=CGDisplayModeGetWidth(current),clh=CGDisplayModeGetHeight(current);
    CGDisplayModeRelease(current);
    std::set<std::tuple<uint32_t,uint32_t,uint32_t>> seen;
    for(CFIndex i=0;i<CFArrayGetCount(modes)&&*count<capacity;++i){
        auto m=(CGDisplayModeRef)CFArrayGetValueAtIndex(modes,i);
        auto w=uint32_t(CGDisplayModeGetPixelWidth(m)),h=uint32_t(CGDisplayModeGetPixelHeight(m)),r=refresh(m);
        auto lw=CGDisplayModeGetWidth(m),lh=CGDisplayModeGetHeight(m);
        if(w<32||h<32||w>8192||h>8192||!lw||!lh||!clw||!clh||
            uint64_t(w)*clw!=uint64_t(cw)*lw||uint64_t(h)*clh!=uint64_t(ch)*lh||
            !CGDisplayModeIsUsableForDesktopGUI(m)||!seen.emplace(w,h,r).second)continue;
        items[(*count)++]={w,h,r};
    }
    CFRelease(modes);return 0;
}
uint32_t nr_mac_permissions(void) {
    return (CGPreflightScreenCaptureAccess()?1u:0u)|(AXIsProcessTrusted()&&CGPreflightPostEventAccess()?2u:0u);
}
void nr_mac_request_permission(uint32_t permission) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if(permission==1)CGRequestScreenCaptureAccess();
        else if(permission==2)AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)@{
            (__bridge id)kAXTrustedCheckOptionPrompt:@YES});
    });
}
int32_t nr_mac_identity_load(uint8_t* data,uint32_t capacity,uint32_t* count,uint32_t interactive) {
    @autoreleasepool {
        if(!data||!count||capacity<65536)return errSecParam;
        *count=0;
        KeychainInteraction interaction(interactive!=0);
        if(interaction.status!=errSecSuccess)return interaction.status;
        NSMutableDictionary* q=[identity_query() mutableCopy];
        q[(__bridge id)kSecReturnData]=@YES;q[(__bridge id)kSecMatchLimit]=(__bridge id)kSecMatchLimitOne;
        CFTypeRef result=nullptr;
        auto status=SecItemCopyMatching((__bridge CFDictionaryRef)q,&result);
        if(status==errSecItemNotFound)return 1;
        if(status!=errSecSuccess)return status;
        if(!result||CFGetTypeID(result)!=CFDataGetTypeID()){if(result)CFRelease(result);return errSecDecode;}
        auto bytes=(CFDataRef)result;
        auto size=CFDataGetLength(bytes);
        if(size<=0||size>capacity){CFRelease(result);return errSecDecode;}
        memcpy(data,CFDataGetBytePtr(bytes),size);*count=uint32_t(size);CFRelease(result);return 0;
    }
}
int32_t nr_mac_identity_create(const uint8_t* data,uint32_t count,uint32_t interactive) {
    @autoreleasepool {
        if(!data||!count||count>65536)return errSecParam;
        KeychainInteraction interaction(interactive!=0);
        if(interaction.status!=errSecSuccess)return interaction.status;
        NSMutableDictionary* q=[identity_query() mutableCopy];
        q[(__bridge id)kSecValueData]=[NSData dataWithBytes:data length:count];
        q[(__bridge id)kSecAttrLabel]=@"NRemote device identity";
        return SecItemAdd((__bridge CFDictionaryRef)q,nullptr);
    }
}
