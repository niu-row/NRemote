#import <AppKit/AppKit.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#include "../../src/NRemote.Mac.Native/UI/VideoView.h"
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <memory>
#include <mutex>
#include <cmath>
using namespace std::chrono_literals;

namespace {
struct MarkerState {
    int width=0,height=0,x=0,y=0;
    std::mutex gate;
    std::condition_variable changed;
    int current=-1,expected=-1;
    bool ended=false;
    double elapsed=-1;
    std::chrono::steady_clock::time_point start{};
    void Stop(){
        {std::lock_guard lock(gate);ended=true;}
        changed.notify_all();
    }
    void Observe(CMSampleBufferRef sample){
        auto observed=std::chrono::steady_clock::now();
        if(!CMSampleBufferIsValid(sample)||!CMSampleBufferDataIsReady(sample))return;
        auto values=CMSampleBufferGetSampleAttachmentsArray(sample,false);
        if(values&&CFArrayGetCount(values)){
            auto attachment=(__bridge NSDictionary*)CFArrayGetValueAtIndex(values,0);
            NSNumber* status=attachment[SCStreamFrameInfoStatus];
            if(status&&status.integerValue!=SCFrameStatusComplete)return;
        }
        auto image=CMSampleBufferGetImageBuffer(sample);
        if(!image||CVPixelBufferGetPixelFormatType(image)!=kCVPixelFormatType_32BGRA||
           CVPixelBufferGetWidth(image)!=size_t(width)||CVPixelBufferGetHeight(image)!=size_t(height))return;
        if(CVPixelBufferLockBaseAddress(image,kCVPixelBufferLock_ReadOnly)!=kCVReturnSuccess)return;
        auto base=static_cast<const uint8_t*>(CVPixelBufferGetBaseAddress(image));
        const auto stride=CVPixelBufferGetBytesPerRow(image);
        int low=255,high=0;
        if(base&&stride>=size_t(width)*4){
            for(int row=y-2;row<=y+2;++row)for(int col=x-2;col<=x+2;++col){
                const auto* p=base+row*stride+col*4;
                for(int i=0;i<3;++i){low=std::min(low,int(p[i]));high=std::max(high,int(p[i]));}
            }
        }else{low=0;high=255;}
        CVPixelBufferUnlockBaseAddress(image,kCVPixelBufferLock_ReadOnly);
        const int color=high<45?0:low>210?1:-1;
        if(color<0)return;
        {
            std::lock_guard lock(gate);
            if(ended)return;
            current=color;
            if(expected==color&&observed>=start){
                elapsed=std::chrono::duration<double,std::milli>(observed-start).count();
                expected=-1;
            }
        }
        changed.notify_all();
    }
};
}
@interface NRMarkerOutput : NSObject<SCStreamOutput,SCStreamDelegate> {
@public std::shared_ptr<MarkerState> marker;
}
@end
@implementation NRMarkerOutput
-(void)stream:(SCStream*)stream didOutputSampleBuffer:(CMSampleBufferRef)sample ofType:(SCStreamOutputType)type{
    if(type==SCStreamOutputTypeScreen)marker->Observe(sample);
}
-(void)stream:(SCStream*)stream didStopWithError:(NSError*)error{marker->Stop();}
@end

namespace {
struct Observation {
    std::shared_ptr<MarkerState> marker=std::make_shared<MarkerState>();
    __strong NRMarkerOutput* output=nil;
    __strong SCStream* stream=nil;
    dispatch_queue_t queue=nullptr;
    ~Observation(){
        marker->Stop();
        if(stream){
            auto stopped=dispatch_semaphore_create(0);
            [stream stopCaptureWithCompletionHandler:^(NSError*){dispatch_semaphore_signal(stopped);}];
            dispatch_semaphore_wait(stopped,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC));
            [stream removeStreamOutput:output type:SCStreamOutputTypeScreen error:nil];
        }
    }
};
}
// Observe only the test process's own viewer window at reduced resolution.
// No screenshots, captured pixels, or arbitrary window access are exported.
// The result includes SCK observation latency: a software upper bound, not
// a photodiode measurement or a cross-machine clock subtraction.
extern "C" __attribute__((visibility("default"))) int nr_probe_latency_open(NrMacVideoView* view,int x,int y,void** result){
    if(!result||!view||!CGPreflightScreenCaptureAccess())return -1;
    *result=nullptr;
    @autoreleasepool {
        auto probe=std::make_unique<Observation>();
        auto state=probe->marker;
        auto raw=state.get();
        __block CGWindowID window=0;
        auto inspect=^{
            if(!view->window.visible||x<0||y<0||uint32_t(x)>=view->width||uint32_t(y)>=view->height)return;
            const auto frame=view->window.frame,bounds=view->surface.bounds;
            const auto scale=view->window.backingScaleFactor;
            auto local=NSMakePoint(NSMinX(bounds)+(x+0.5)*NSWidth(bounds)/view->width,
                                   NSMinY(bounds)+(y+0.5)*NSHeight(bounds)/view->height);
            auto point=[view->window convertPointToScreen:[view->surface convertPoint:local toView:nil]];
            raw->width=int(std::round(NSWidth(frame)*scale/4));
            raw->height=int(std::round(NSHeight(frame)*scale/4));
            raw->x=int(std::floor((point.x-NSMinX(frame))*raw->width/NSWidth(frame)));
            raw->y=int(std::floor((NSMaxY(frame)-point.y)*raw->height/NSHeight(frame)));
            if(raw->x>=2&&raw->y>=2&&raw->x+2<raw->width&&raw->y+2<raw->height)
                window=CGWindowID(view->window.windowNumber);
        };
        if(NSThread.isMainThread)inspect();else dispatch_sync(dispatch_get_main_queue(),inspect);
        if(!window)return -2;
        __block SCWindow* target=nil;
        auto found=dispatch_semaphore_create(0);
        [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
            completionHandler:^(SCShareableContent* content,NSError* error){
                if(!error)for(SCWindow* w in content.windows)if(w.windowID==window){target=w;break;}
                dispatch_semaphore_signal(found);
            }];
        if(dispatch_semaphore_wait(found,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC))||!target)return -3;
        auto filter=[[SCContentFilter alloc]initWithDesktopIndependentWindow:target];
        auto config=[SCStreamConfiguration new];
        config.width=raw->width;config.height=raw->height;
        config.pixelFormat=kCVPixelFormatType_32BGRA;
        config.minimumFrameInterval=CMTimeMake(1,120);
        config.queueDepth=3;config.showsCursor=NO;
        if(@available(macOS 14.0,*))config.ignoreShadowsSingleWindow=YES;
        probe->output=[NRMarkerOutput new];probe->output->marker=state;
        probe->queue=dispatch_queue_create("org.nremote.probe.marker",DISPATCH_QUEUE_SERIAL);
        probe->stream=[[SCStream alloc]initWithFilter:filter configuration:config delegate:probe->output];
        NSError* error=nil;
        if(![probe->stream addStreamOutput:probe->output type:SCStreamOutputTypeScreen sampleHandlerQueue:probe->queue error:&error])return -4;
        auto started=dispatch_semaphore_create(0);
        __block BOOL ok=NO;
        [probe->stream startCaptureWithCompletionHandler:^(NSError* error){ok=error==nil;dispatch_semaphore_signal(started);}];
        if(dispatch_semaphore_wait(started,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC))||!ok)return -5;
        {
            std::unique_lock lock(state->gate);
            if(!state->changed.wait_for(lock,3s,[&]{return state->ended||state->current==1;})||state->ended)return -6;
        }
        *result=probe.release();return 0;
    }
}
extern "C" __attribute__((visibility("default"))) int nr_probe_latency_arm(void* handle,int expected){
    if(!handle||(expected!=0&&expected!=1))return -1;
    auto state=static_cast<Observation*>(handle)->marker;
    std::lock_guard lock(state->gate);
    if(state->ended||state->expected!=-1||state->current!=1-expected)return -2;
    state->elapsed=-1;state->expected=expected;state->start=std::chrono::steady_clock::now();
    return 0;
}
extern "C" __attribute__((visibility("default"))) int nr_probe_latency_wait(void* handle,double* elapsed){
    if(!handle||!elapsed)return -1;
    auto state=static_cast<Observation*>(handle)->marker;
    std::unique_lock lock(state->gate);
    if(!state->changed.wait_for(lock,3s,[&]{return state->ended||state->elapsed>=0;})||state->ended)return -2;
    *elapsed=state->elapsed;return 0;
}
extern "C" __attribute__((visibility("default"))) void nr_probe_latency_close(void* handle){
    delete static_cast<Observation*>(handle);
}
