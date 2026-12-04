#import <AppKit/AppKit.h>
#import <ApplicationServices/ApplicationServices.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#include <cmath>
#include <memory>
#include "../../src/NRemote.Mac.Native/UI/VideoView.h"
#include "../../src/NRemote.Mac.Native/Input/WheelInput.h"

// Test-only AppKit window, never linked into NRemote.app. Observe only our
// own fixed probe events, not global input or the contents of other windows.
@interface NRProbeView : NSView
@property(nonatomic) int moves,downs,ups,wheel,keyDowns,keyUps;
@end
@implementation NRProbeView
-(BOOL)acceptsFirstResponder{return YES;}
-(BOOL)acceptsFirstMouse:(NSEvent*)event{(void)event;return YES;}
-(void)mouseMoved:(NSEvent*)event{(void)event;++_moves;}
-(void)mouseDown:(NSEvent*)event{(void)event;++_downs;}
-(void)mouseUp:(NSEvent*)event{(void)event;++_ups;}
-(void)scrollWheel:(NSEvent*)event{_wheel+=int(std::lround(event.deltaY));}
-(void)keyDown:(NSEvent*)event{if(event.keyCode==105)++_keyDowns;}
-(void)keyUp:(NSEvent*)event{if(event.keyCode==105)++_keyUps;}
@end

namespace {
void main_sync(dispatch_block_t b){if(NSThread.isMainThread)b();else dispatch_sync(dispatch_get_main_queue(),b);}
struct Probe {
    NSWindow* __strong window=nil;
    NRProbeView* __strong view=nil;
    CGPoint target{},original{};
    CGDirectDisplayID display=0;
    CGRect bounds{};
};
bool pointer(CGPoint& p){
    auto event=CGEventCreate(nullptr);if(!event)return false;
    p=CGEventGetLocation(event);CFRelease(event);return true;
}
bool at_target(Probe& p){
    CGPoint point{};return pointer(point)&&std::abs(point.x-p.target.x)<=0.5&&std::abs(point.y-p.target.y)<=0.5;
}
bool no_local_buttons(){
    for(unsigned i=0;i<5;++i)if(CGEventSourceButtonState(kCGEventSourceStateHIDSystemState,CGMouseButton(i)))return false;
    auto flags=CGEventSourceFlagsState(kCGEventSourceStateHIDSystemState);
    return !(flags&(kCGEventFlagMaskShift|kCGEventFlagMaskControl|kCGEventFlagMaskAlternate|kCGEventFlagMaskCommand));
}
bool focused(Probe& p){
    return p.window.isVisible&&NSApp.isActive&&NSApp.keyWindow==p.window&&
        p.window.firstResponder==p.view&&CGDisplayIsActive(p.display)&&
        CGRectEqualToRect(CGDisplayBounds(p.display),p.bounds);
}
bool uncovered(Probe& p){
    // Inspect window IDs and bounds only. No names, titles or pixels.
    auto list=CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly|kCGWindowListExcludeDesktopElements,kCGNullWindowID);
    if(!list)return false;
    bool ok=false;
    for(NSDictionary* w in (__bridge NSArray*)list){
        CGRect bounds{};
        if(!CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)w[(__bridge id)kCGWindowBounds],&bounds)||
           !CGRectContainsPoint(bounds,p.target))continue;
        ok=[w[(__bridge id)kCGWindowNumber] unsignedIntValue]==uint32_t(p.window.windowNumber);
        break;
    }
    CFRelease(list);return ok;
}
}
extern "C" {
__attribute__((visibility("default"))) int nr_probe_open(uint32_t display,int32_t x,int32_t y,uint32_t width,uint32_t height,void** result){
    if(!result||!width||!height)return -1;*result=nullptr;
    __block int status=-2;
    auto p=std::make_unique<Probe>();auto raw=p.get();
    main_sync(^{
        uint32_t count=0;
        CGDirectDisplayID ids[32]{};
        status=-10;
        if(CGGetActiveDisplayList(32,ids,&count)!=kCGErrorSuccess||count!=1||ids[0]!=display||display!=CGMainDisplayID())return;
        status=-11;
        if(!(CGPreflightPostEventAccess()&&AXIsProcessTrusted())||!pointer(raw->original))return;
        auto bounds=CGDisplayBounds(display);
        status=-12;
        if(bounds.size.width<640||bounds.size.height<480||x!=0||y!=0)return;
        status=-13;
        if(CGEventSourceSecondsSinceLastEventType(kCGEventSourceStateHIDSystemState,kCGAnyInputEventType)<1.2||
           !no_local_buttons())return;
        NSScreen* screen=NSScreen.mainScreen;
        status=-14;
        if(!screen||[screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue]!=display)return;
        raw->display=display;raw->bounds=bounds;
        // The fixed protocol target is 400 physical pixels from each edge.
        raw->target=CGPointMake(bounds.origin.x+400.0*bounds.size.width/width,
                                bounds.origin.y+400.0*bounds.size.height/height);
        auto center=NSMakePoint(screen.frame.origin.x+raw->target.x-bounds.origin.x,
            NSMaxY(screen.frame)-(raw->target.y-bounds.origin.y));
        auto rect=NSMakeRect(center.x-140,center.y-95,280,190);
        status=-15;
        if(!NSContainsRect(screen.visibleFrame,rect))return;
        raw->window=[[NSWindow alloc]initWithContentRect:rect styleMask:NSWindowStyleMaskTitled
            backing:NSBackingStoreBuffered defer:NO screen:screen];
        raw->window.title=@"NRemote isolated input verification";
        raw->window.releasedWhenClosed=NO;raw->window.acceptsMouseMovedEvents=YES;
        raw->window.level=NSFloatingWindowLevel;
        raw->view=[[NRProbeView alloc]initWithFrame:NSMakeRect(0,0,280,190)];
        raw->window.contentView=raw->view;
        [raw->window makeKeyAndOrderFront:nil];[raw->window makeFirstResponder:raw->view];
        status=0;
    });
    if(status==0)*result=p.release();
    return status;
}
__attribute__((visibility("default"))) int nr_probe_before(void* handle,int step){
    if(!handle||step<0||step>5)return -1;
    auto& p=*static_cast<Probe*>(handle);auto raw=&p;
    __block int status=-2;
    main_sync(^{
        status=-21;if(!focused(*raw))return;
        status=-22;if(!uncovered(*raw))return;
        status=-23;if(!no_local_buttons())return;
        if(step==0){
            status=-24;
            if(CGEventSourceSecondsSinceLastEventType(kCGEventSourceStateHIDSystemState,kCGAnyInputEventType)<1.2)return;
        }else{status=-25;if(!at_target(*raw))return;}
        status=-26;
        if((step==0||step==3||step==5)&&CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState,105))return;
        status=0;
    });
    return status;
}
__attribute__((visibility("default"))) int nr_probe_after(void* handle,int step){
    if(!handle||step<0||step>6)return -1;
    auto raw=static_cast<Probe*>(handle);
    __block int status=0;
    main_sync(^{
        auto v=raw->view;
        if(!focused(*raw)){status=-2;return;}
        switch(step){
            case 0:status=at_target(*raw)&&v.moves>0;break;
            case 1:status=v.downs==1&&v.ups==1;break;
            case 2:status=v.wheel!=0;break;
            case 3:status=v.keyDowns==1;break;
            case 4:status=v.keyUps==1&&!CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState,105);break;
            case 5:status=v.keyDowns==2;break;
            case 6:status=v.keyUps==2&&!CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState,105);break;
        }
    });
    return status;
}
__attribute__((visibility("default"))) void nr_probe_close(void* handle){
    if(!handle)return;
    auto p=std::unique_ptr<Probe>(static_cast<Probe*>(handle));auto raw=p.get();
    main_sync(^{
        if(focused(*raw)&&at_target(*raw)&&uncovered(*raw)&&no_local_buttons())CGWarpMouseCursorPosition(raw->original);
        [raw->window close];raw->window=nil;raw->view=nil;
    });
}
}

@interface NSObject (NRProbeChrome)
-(void)setImmersiveLayout:(BOOL)enabled;
-(void)closeImmersivePanel:(BOOL)restoreFocus;
-(void)layoutImmersiveChrome;
-(void)moveCapsule:(CGFloat)delta finished:(BOOL)finished;
-(NSApplicationPresentationOptions)window:(NSWindow*)window willUseFullScreenPresentationOptions:(NSApplicationPresentationOptions)options;
@end
extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_layout(NrMacVideoView* v){
    if(!v)return -1;
    __block int result=-2;
    main_sync(^{
        id delegate=v->delegate;
        NSView* content=v->window.contentView;
        NSView* bar=[delegate valueForKey:@"toolbarBar"];
        NSButton* capsule=[delegate valueForKey:@"capsule"];
        NSStackView* toolbar=[delegate valueForKey:@"toolbar"];
        if(!bar||!capsule||!toolbar||v->status.hidden||bar.hidden||!capsule.hidden)return;
        auto options=[delegate window:v->window willUseFullScreenPresentationOptions:NSApplicationPresentationAutoHideMenuBar|NSApplicationPresentationAutoHideDock];
        if(options!=(NSApplicationPresentationFullScreen|NSApplicationPresentationHideMenuBar|NSApplicationPresentationHideDock)){result=-4;return;}
        id savedPosition=[delegate valueForKey:@"capsulePosition"];
        [delegate setImmersiveLayout:YES];
        [content layoutSubtreeIfNeeded];
        uint32_t width=v->width,height=v->height;
        auto full=[&](){
            return NSEqualRects(v->surface.frame,content.bounds)&&
                v->status.hidden&&v->width==width&&v->height==height&&width>0&&height>0;
        };
        auto hit=[&](NSPoint p){return [content hitTest:[content convertPoint:p toView:content.superview]];};
        auto inside=[&](NSView* child,NSView* root){return child==root||(child&&[child isDescendantOf:root]);};
        do{
            if(!full()||!bar.hidden||capsule.hidden||NSWidth(capsule.frame)>64||NSHeight(capsule.frame)>24){result=-5;break;}
            NSPoint left=NSMakePoint(NSMinX(content.bounds)+1,NSMaxY(content.bounds)-1);
            NSPoint right=NSMakePoint(NSMaxX(content.bounds)-1,NSMaxY(content.bounds)-1);
            if(hit(left)!=v->surface||hit(right)!=v->surface||hit(NSMakePoint(NSMidX(capsule.frame),NSMidY(capsule.frame)))!=capsule){result=-6;break;}
            [capsule performClick:nil];[content layoutSubtreeIfNeeded];
            if(bar.hidden||!full()||toolbar.orientation!=NSUserInterfaceLayoutOrientationVertical||
                NSWidth(bar.frame)>350||!NSContainsRect(content.bounds,bar.frame)||
                !inside(hit(NSMakePoint(NSMidX(bar.frame),NSMidY(bar.frame))),bar)){
                NSLog(@"Expanded panel: hidden=%d full=%d orientation=%ld panel=%@ content=%@ hit=%@",bar.hidden,full(),(long)toolbar.orientation,NSStringFromRect(bar.frame),NSStringFromRect(content.bounds),hit(NSMakePoint(NSMidX(bar.frame),NSMidY(bar.frame))));
                result=-7;break;
            }
            [capsule performClick:nil];[content layoutSubtreeIfNeeded];
            if(!bar.hidden||!full()){result=-8;break;}
            // Relocation clamps at the edges without affecting the drawable.
            [delegate moveCapsule:-100000 finished:NO];
            [content layoutSubtreeIfNeeded];
            if(NSMinX(capsule.frame)<NSMinX(content.bounds)||NSMinX(capsule.frame)>NSMinX(content.bounds)+8||!full()){result=-9;break;}
            [delegate moveCapsule:100000 finished:NO];
            [capsule performClick:nil];[content layoutSubtreeIfNeeded];
            if(NSMaxX(capsule.frame)>NSMaxX(content.bounds)||!NSContainsRect(content.bounds,bar.frame)||!full()){result=-10;break;}
            [delegate closeImmersivePanel:YES];
            if(!bar.hidden||!full()){result=-11;break;}
            result=0;
        }while(false);
        [delegate setValue:savedPosition forKey:@"capsulePosition"];
        [delegate setImmersiveLayout:NO];
        if(v->status.hidden||bar.hidden||!capsule.hidden||toolbar.orientation!=NSUserInterfaceLayoutOrientationHorizontal||
            NSHeight(v->surface.frame)>=NSHeight(content.bounds))result=-3;
    });
    return result;
}
extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_click(NrMacVideoView* v,int x,int y){
    if(!v)return -1;
    __block int result=-2;
    main_sync(^{
        if(!v->input||x<0||y<0||uint32_t(x)>=v->width||uint32_t(y)>=v->height)return;
        // Build the test event from the surface frame in window coordinates,
        // not by reversing the implementation under test. AppKit backing
        // coordinates of a flipped view have a negative vertical origin.
        const NSRect windowRect=[v->surface convertRect:v->surface.bounds toView:nil];
        const double scale=v->window.backingScaleFactor;
        auto point=NSMakePoint(NSMinX(windowRect)+(x+0.5)/scale,
                               NSMaxY(windowRect)-(y+0.5)/scale);
        // Deliver only to the test application's own video surface, never
        // post a global mouse event on the controller machine.
        for(auto type:{NSEventTypeMouseMoved,NSEventTypeLeftMouseDown,NSEventTypeLeftMouseUp}){
            NSEvent* event=[NSEvent mouseEventWithType:type location:point modifierFlags:0
                timestamp:NSProcessInfo.processInfo.systemUptime windowNumber:v->window.windowNumber
                context:nil eventNumber:0 clickCount:1 pressure:1];
            if(type==NSEventTypeMouseMoved)[v->surface mouseMoved:event];
            else if(type==NSEventTypeLeftMouseDown)[v->surface mouseDown:event];
            else [v->surface mouseUp:event];
        }
        result=0;
    });
    return result;
}

extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_presented(NrMacVideoView* v,const NrMacViewport* expected){
    if(!v||!expected)return -1;
    NrMacViewport actual{};
    return v->presentation->Displayed(actual)&&std::memcmp(&actual,expected,sizeof(actual))==0?1:0;
}

extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_fullscreen(NrMacVideoView* v,int action){
    if(!v)return -1;
    __block int result=0;
    main_sync(^{
        BOOL full=(v->window.styleMask&NSWindowStyleMaskFullScreen)!=0;
        if(action<0){
            NSButton* button=[v->delegate valueForKey:@"full"];
            // AppKit's application request includes the native fullscreen
            // flags. On macOS 15 the effective system flags can omit the
            // two hide bits even while the application requests them.
            const auto flags=NSApp.presentationOptions;
            const bool hidden=(flags&NSApplicationPresentationHideMenuBar)&&(flags&NSApplicationPresentationHideDock)&&
                !(flags&(NSApplicationPresentationAutoHideMenuBar|NSApplicationPresentationAutoHideDock));
            result=full&&[button.title isEqualToString:@"退出全屏"]&&hidden?1:!full&&[button.title isEqualToString:@"全屏"]?0:2;
        }else if(full!=(action!=0))[v->window toggleFullScreen:nil];
    });
    return result;
}
// Only capture this verification program's own viewer. The Windows sender
// supplies a blank isolated probe window and a standard crosshair cursor.
// No captured images are stored; return only the measured crosshair error.
extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_cursor(NrMacVideoView* v,int x,int y,int* dx,int* dy,int clean){
    if(!v||!dx||!dy||!CGPreflightScreenCaptureAccess())return -1;
    if(@available(macOS 14.0,*)){
        __block CGWindowID id=0;
        __block int w=0,h=0,px=0,py=0;
        main_sync(^{
            if(!v->window.visible)return;
            const NSRect f=v->window.frame,b=v->surface.bounds;
            const double scale=v->window.backingScaleFactor;
            auto local=NSMakePoint(NSMinX(b)+(x+0.5)*NSWidth(b)/v->width,
                                   NSMinY(b)+(y+0.5)*NSHeight(b)/v->height);
            auto p=[v->window convertPointToScreen:[v->surface convertPoint:local toView:nil]];
            id=CGWindowID(v->window.windowNumber);w=int(std::round(NSWidth(f)*scale));h=int(std::round(NSHeight(f)*scale));
            px=int(std::floor((p.x-NSMinX(f))*scale));py=int(std::floor((NSMaxY(f)-p.y)*scale));
        });
        if(!id||w<=0||h<=0)return -2;
        auto ready=dispatch_semaphore_create(0);
        __block SCWindow* target=nil;
        [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
            completionHandler:^(SCShareableContent* content,NSError* error){
                if(!error)for(SCWindow* window in content.windows)if(window.windowID==id){target=window;break;}
                dispatch_semaphore_signal(ready);
            }];
        if(dispatch_semaphore_wait(ready,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC))||!target)return -3;
        auto filter=[[SCContentFilter alloc]initWithDesktopIndependentWindow:target];
        auto config=[SCStreamConfiguration new];config.width=w;config.height=h;config.showsCursor=NO;config.ignoreShadowsSingleWindow=YES;
        auto captured=dispatch_semaphore_create(0);
        __block NSBitmapImageRep* image=nil;
        [SCScreenshotManager captureImageWithFilter:filter configuration:config completionHandler:^(CGImageRef frame,NSError* error){
            if(frame&&!error)image=[[NSBitmapImageRep alloc]initWithCGImage:frame];
            dispatch_semaphore_signal(captured);
        }];
        if(dispatch_semaphore_wait(captured,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC))||!image)return -4;
        if(image.pixelsWide!=w||image.pixelsHigh!=h)return -5;
        // Crosshair is dark on the probe's uniform white client surface.
        // Include enough of the cursor to detect a genuine displacement.
        constexpr int radius=36;
        int left=w,right=-1,top=h,bottom=-1,count=0,white=0;
        for(int y0=std::max(0,py-radius);y0<=std::min(h-1,py+radius);++y0)
            for(int x0=std::max(0,px-radius);x0<=std::min(w-1,px+radius);++x0){
                NSColor* c=[[image colorAtX:x0 y:y0] colorUsingColorSpace:NSColorSpace.deviceRGBColorSpace];
                if(!c)continue;
                if(c.redComponent>0.78&&c.greenComponent>0.78&&c.blueComponent>0.78)++white;
                if(c.redComponent<0.30&&c.greenComponent<0.30&&c.blueComponent<0.30){
                    left=std::min(left,x0);right=std::max(right,x0);top=std::min(top,y0);bottom=std::max(bottom,y0);++count;
                }
            }
        if(clean){
            fprintf(stderr,"Cursorless sample white=%d dark=%d at %d,%d\n",white,count,px,py);
            return white>(2*radius+1)*(2*radius+1)*0.95&&count==0?0:-8;
        }
        if(count<5||white<radius*radius||left==px-radius||right==px+radius||top==py-radius||bottom==py+radius){
            fprintf(stderr,"Cursor sample image %dx%d target %d,%d: white=%d dark=%d bounds=%d,%d,%d,%d\n",w,h,px,py,white,count,left,top,right,bottom);
            return -6;
        }
        *dx=(left+right)/2-px;*dy=(top+bottom)/2-py;
        return 0;
    }
    return -7;
}

extern "C" __attribute__((visibility("default"))) int nr_probe_viewer_vsync(NrMacVideoView* v,int sync){
    if(!v)return -1;
    main_sync(^{v->layer.displaySyncEnabled=sync!=0;});
    return 0;
}

#ifdef NR_FULLSCREEN_PROBE
#include <cstdio>
static bool verifyWheelInput(){
    nr::mac::WheelInput wheel;
    // Synthesize events in memory, never post to the OS input queue.
    auto send=[&](CGScrollEventUnit unit,int32_t amount,int64_t phase=0,int64_t momentum=0,int32_t horizontal=0){
        auto raw=CGEventCreateScrollWheelEvent2(nullptr,unit,2,amount,horizontal,0);
        if(!raw)return INT32_MIN;
        CGEventSetIntegerValueField(raw,kCGScrollWheelEventScrollPhase,phase);
        CGEventSetIntegerValueField(raw,kCGScrollWheelEventMomentumPhase,momentum);
        NSEvent* event=[NSEvent eventWithCGEvent:raw];
        CFRelease(raw);
        return event?wheel.Consume(event):INT32_MIN;
    };
    if(send(kCGScrollEventUnitLine,1)!=120||send(kCGScrollEventUnitLine,-2)!=-240||
        send(kCGScrollEventUnitLine,30)!=1200)return false;
    // Precision events use native point deltas, not their accelerated line
    // equivalent. Small active movements must be sent without accumulation.
    if(send(kCGScrollEventUnitPixel,1,kCGScrollPhaseBegan)!=2||
        send(kCGScrollEventUnitPixel,3,kCGScrollPhaseChanged)!=6||
        send(kCGScrollEventUnitPixel,-6,kCGScrollPhaseChanged)!=-12||
        send(kCGScrollEventUnitPixel,80,kCGScrollPhaseEnded)!=0)return false;
    for(int64_t phase:{kCGMomentumScrollPhaseBegin,kCGMomentumScrollPhaseContinue,kCGMomentumScrollPhaseEnd})
        if(send(kCGScrollEventUnitPixel,80,0,phase)!=0)return false;
    // Ignore minor vertical drift when a gesture is primarily horizontal.
    if(send(kCGScrollEventUnitPixel,2,kCGScrollPhaseBegan,0,10)!=0||
        send(kCGScrollEventUnitPixel,3,kCGScrollPhaseChanged,0,3)!=0||
        send(kCGScrollEventUnitPixel,-5,kCGScrollPhaseChanged,0,1)!=-10||
        send(kCGScrollEventUnitPixel,2,kCGScrollPhaseChanged,0,2)!=4||
        send(kCGScrollEventUnitPixel,80,kCGScrollPhaseCancelled)!=0)return false;
    if(send(kCGScrollEventUnitPixel,1,kCGScrollPhaseBegan)!=2||
        send(kCGScrollEventUnitPixel,0,kCGScrollPhaseEnded)!=0||
        send(kCGScrollEventUnitPixel,-1,kCGScrollPhaseBegan)!=-2)return false;
    wheel.Reset();
    return send(kCGScrollEventUnitLine,-1)==-120;
}
static int moves=0,releases=0;
static void viewer_event(int32_t kind,int32_t,int32_t,uint32_t,int32_t,const NrMacViewport*){
    if(kind==1)++moves;if(kind==5)++releases;
}
static int verifyLiveFullscreen(NrMacVideoView* v){
    [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
    [NSApp finishLaunching];
    [v->window makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    auto wait=[&](auto predicate){
        const auto deadline=[NSDate dateWithTimeIntervalSinceNow:8];
        while(!predicate()&&deadline.timeIntervalSinceNow>0){
            auto event=[NSApp nextEventMatchingMask:NSEventMaskAny untilDate:[NSDate dateWithTimeIntervalSinceNow:0.025]
                inMode:NSDefaultRunLoopMode dequeue:YES];
            if(event)[NSApp sendEvent:event];
            [NSApp updateWindows];
        }
        return predicate();
    };
    if(!wait([&]{return NSApp.active&&v->window.keyWindow;}))return -15;
    const auto before=NSApp.presentationOptions;
    const auto beforeSystem=NSApp.currentSystemPresentationOptions;
    [v->window toggleFullScreen:nil];
    bool entered=wait([&]{return nr_probe_viewer_fullscreen(v,-1)==1;});
    int result=entered?0:-16;
    if(!entered){
        NSButton* full=[v->delegate valueForKey:@"full"];
        fprintf(stderr,"Live fullscreen transition: style=%d, active=%d, key=%d, options=0x%lx, title=%s\n",
            !!(v->window.styleMask&NSWindowStyleMaskFullScreen),NSApp.active,v->window.keyWindow,
            (unsigned long)NSApp.currentSystemPresentationOptions,full.title.UTF8String);
        fprintf(stderr,"Requested presentation options: 0x%lx; owned=%d\n",(unsigned long)NSApp.presentationOptions,
            [[v->delegate valueForKey:@"presentationOwned"] boolValue]);
    }
    if(entered){
        const auto flags=NSApp.currentSystemPresentationOptions;
        printf("Native fullscreen: requested=0x%lx, system-reported=0x%lx\n",
            (unsigned long)NSApp.presentationOptions,(unsigned long)flags);
        NSView* content=v->window.contentView;
        NSButton* capsule=[v->delegate valueForKey:@"capsule"];
        NSView* bar=[v->delegate valueForKey:@"toolbarBar"];
        uint32_t w=v->width,h=v->height;
        [capsule performClick:nil];[content layoutSubtreeIfNeeded];
        if(bar.hidden||!NSContainsRect(content.bounds,bar.frame)||!NSEqualRects(v->surface.frame,content.bounds)||w!=v->width||h!=v->height)result=-17;
        [capsule performClick:nil];
        if(!bar.hidden)result=-18;
    }
    if(v->window.styleMask&NSWindowStyleMaskFullScreen){
        [v->window toggleFullScreen:nil];
        if(!wait([&]{return nr_probe_viewer_fullscreen(v,-1)==0&&
            NSApp.presentationOptions==before&&NSApp.currentSystemPresentationOptions==beforeSystem;}))result=-19;
    }
    if(!result)puts("PASS actual native fullscreen requests hidden menu bar and Dock, overlays the capsule panel, and restores presentation options.");
    return result;
}
int main(int argc,char** argv){
    @autoreleasepool{
        bool live=argc==2&&std::strcmp(argv[1],"--live")==0;
        if(argc!=1&&!live)return 2;
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        if(!verifyWheelInput()){fprintf(stderr,"Wheel input probe failed.\n");return 1;}
        puts("PASS device-specific wheel scaling, dominant-axis selection, short gestures and momentum suppression.");
        // Hidden, never orders front, activates, captures a screen, or
        // posts an input event to the user's running remote application.
        auto v=nr_create_video_view("NRemote fullscreen layout verification",viewer_event);
        if(!v){fprintf(stderr,"Cannot create viewer\n");return 1;}
        // Exercise the real controls in their enabled state, including
        // longer labels produced by the system-scale and custom zoom menus.
        NSPopUpButton* scale=[v->delegate valueForKey:@"systemScaleMenu"];
        [scale addItemsWithTitles:@[@"系统比例（保持分辨率）",@"150% · 1920 × 1200",@"手动比例不影响分辨率跟随"]];
        scale.enabled=YES;
        NSButton* audio=[v->delegate valueForKey:@"audioMute"];
        audio.enabled=YES;audio.title=@"取消静音";
        NSButton* control=[v->delegate valueForKey:@"control"];
        control.enabled=YES;control.state=NSControlStateValueOn;
        NSPopUpButton* clipboard=[v->delegate valueForKey:@"clipboardMenu"];
        clipboard.enabled=YES;
        NSView* zoom=[v->delegate valueForKey:@"zoomGroup"];
        zoom.hidden=NO;
        int result=nr_probe_viewer_layout(v);
        if(!result){
            [v->delegate setImmersiveLayout:YES];
            [v->window.contentView layoutSubtreeIfNeeded];
            NrMacViewport raster{v->width,v->height,v->width,v->height,0,0,int32_t(v->width),int32_t(v->height),0,0,int32_t(v->width),int32_t(v->height)};
            v->presentation->Request(raster);
            uint64_t version=0;NrMacViewport requested{};
            v->presentation->Requested(requested,version);v->presentation->Presented(raster,version);
            v->input=true;
            NSView* content=v->window.contentView;
            NSButton* capsule=[v->delegate valueForKey:@"capsule"];
            auto event=[&](NSPoint point){
                return [NSEvent mouseEventWithType:NSEventTypeMouseMoved location:[content convertPoint:point toView:nil]
                    modifierFlags:0 timestamp:0 windowNumber:v->window.windowNumber context:nil eventNumber:0 clickCount:0 pressure:0];
            };
            moves=releases=0;
            [v->surface mouseMoved:event(NSMakePoint(2,NSMaxY(content.bounds)-2))];
            if(moves!=1||releases!=0)result=-12;
            [v->surface mouseMoved:event(NSMakePoint(NSMidX(capsule.frame),NSMidY(capsule.frame)))];
            if(moves!=1||releases!=0)result=-13;
            [capsule performClick:nil];
            NSView* bar=[v->delegate valueForKey:@"toolbarBar"];
            [v->surface mouseMoved:event(NSMakePoint(NSMidX(bar.frame),NSMidY(bar.frame)))];
            if(moves!=1||releases==0)result=-14;
            [v->delegate closeImmersivePanel:NO];
        }
        if(!result&&live){
            v->input=false;
            [v->delegate setImmersiveLayout:NO];
            result=verifyLiveFullscreen(v);
        }
        nr_mac_ui_video_close(v);
        if(result){fprintf(stderr,"Fullscreen probe failed: %d\n",result);return 1;}
        puts("PASS fullscreen flags, compact capsule, collapsed/expanded geometry, clamped relocation, remote hit routing, input release and restoration.");
        return 0;
    }
}
#endif
