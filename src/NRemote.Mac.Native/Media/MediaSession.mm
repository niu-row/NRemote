#import <AppKit/AppKit.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <AudioToolbox/AudioToolbox.h>
#include "../Audio/AudioOutput.h"
#import <CoreImage/CoreImage.h>
#import <Metal/Metal.h>
#import <QuartzCore/CAMetalLayer.h>
#include "../Codec/VideoToolboxCodec.h"
#include "../UI/VideoView.h"
#include "../Platform/Display.h"
#include "../../NRemote.Media/Transport/RtcPeer.h"
#include "../../NRemote.Media/Timing/FramePacer.h"
#include "../../NRemote.Media/Timing/MediaTiming.h"
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstring>
#include <thread>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <cmath>
#include <condition_variable>
#include <utility>

using namespace std::chrono_literals;
namespace {
class FrameSlot {
public:
    ~FrameSlot(){std::lock_guard lock(mutex);if(frame)CVPixelBufferRelease(frame);}
    void Put(CVPixelBufferRef image){
        if(stopped||!image)return;
        if(CVPixelBufferGetWidth(image)!=width||CVPixelBufferGetHeight(image)!=height){error=-31;return;}
        if(CVPixelBufferGetPixelFormatType(image)!=nr::mac::CaptureFormat(codec)||(nr::IsHdr(codec)&&!nr::mac::HdrImage(image))){error=-33;return;}
        {
            std::lock_guard lock(mutex);
            if(frame)CVPixelBufferRelease(frame);
            frame=CVPixelBufferRetain(image);++revision;
        }
        ready.notify_one();
        if(wake)wake->Notify();
    }
    CVPixelBufferRef Latest(uint64_t& version,uint64_t known,bool repeat,bool wait){
        std::unique_lock lock(mutex);
        if(wait&&!repeat)ready.wait_for(lock,4ms,[&]{return revision!=known||stopped||error;});
        version=revision;
        return frame&&(repeat||revision!=known)?CVPixelBufferRetain(frame):nullptr;
    }
    uint32_t width=0,height=0;
    nr::VideoCodec codec=nr::VideoCodec::H264Main;
    std::atomic<bool> stopped{false};
    std::atomic<int32_t> error{0},audio_error{0};
    std::shared_ptr<nr::AudioFifo> audio;
    std::shared_ptr<nr::MediaWake> wake;
private:
    std::mutex mutex;
    std::condition_variable ready;
    CVPixelBufferRef frame=nullptr;
    uint64_t revision=0;
};
}
@interface NRCaptureOutput : NSObject<SCStreamOutput,SCStreamDelegate> {
@public std::shared_ptr<FrameSlot> slot;
}
@end
@implementation NRCaptureOutput
-(void)stream:(SCStream*)stream didOutputSampleBuffer:(CMSampleBufferRef)sample ofType:(SCStreamOutputType)type {
    if(!CMSampleBufferIsValid(sample)||!CMSampleBufferDataIsReady(sample)||slot->stopped)return;
    if(type==SCStreamOutputTypeAudio){
        if(!slot->audio||slot->audio_error)return;
        auto format=CMSampleBufferGetFormatDescription(sample);
        const auto* asbd=format?CMAudioFormatDescriptionGetStreamBasicDescription(format):nullptr;
        if(!asbd||asbd->mFormatID!=kAudioFormatLinearPCM||!(asbd->mFormatFlags&kAudioFormatFlagIsFloat)||
            asbd->mBitsPerChannel!=32||asbd->mSampleRate!=nr::AudioRate||asbd->mChannelsPerFrame!=nr::AudioChannels){
            slot->audio_error=-41;return;
        }
        struct StereoList {AudioBufferList list;AudioBuffer second;} buffers{};
        CMBlockBufferRef block=nullptr;
        auto status=CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(sample,nullptr,&buffers.list,sizeof(buffers),
            kCFAllocatorDefault,kCFAllocatorDefault,kCMSampleBufferFlag_AudioBufferList_Assure16ByteAlignment,&block);
        if(status){if(block)CFRelease(block);slot->audio_error=-42;return;}
        auto frames=CMSampleBufferGetNumSamples(sample);
        if(frames>0&&frames<=nr::AudioRate){
            auto& list=buffers.list;
            if(list.mNumberBuffers==1&&list.mBuffers[0].mNumberChannels==2&&list.mBuffers[0].mData&&
                list.mBuffers[0].mDataByteSize>=uint64_t(frames)*8){
                slot->audio->Push(static_cast<const float*>(list.mBuffers[0].mData),size_t(frames));
            }else if(list.mNumberBuffers==2&&list.mBuffers[0].mNumberChannels==1&&buffers.second.mNumberChannels==1&&
                list.mBuffers[0].mData&&buffers.second.mData&&
                list.mBuffers[0].mDataByteSize>=uint64_t(frames)*4&&buffers.second.mDataByteSize>=uint64_t(frames)*4){
                auto l=static_cast<const float*>(list.mBuffers[0].mData),r=static_cast<const float*>(buffers.second.mData);
                nr::AudioBlock pcm{};
                for(size_t offset=0;offset<size_t(frames);offset+=nr::AudioFrames){
                    auto count=std::min(size_t(nr::AudioFrames),size_t(frames)-offset);
                    for(size_t i=0;i<count;++i){pcm[2*i]=l[offset+i];pcm[2*i+1]=r[offset+i];}
                    slot->audio->Push(pcm.data(),count);
                }
            }else slot->audio_error=-43;
        }
        if(block)CFRelease(block);return;
    }
    if(type!=SCStreamOutputTypeScreen)return;
    CFArrayRef values=CMSampleBufferGetSampleAttachmentsArray(sample,false);
    if(values&&CFArrayGetCount(values)){
        NSDictionary* attachment=(__bridge NSDictionary*)CFArrayGetValueAtIndex(values,0);
        NSNumber* status=attachment[SCStreamFrameInfoStatus];
        if(status&&status.integerValue!=SCFrameStatusComplete)return;
    }
    slot->Put(CMSampleBufferGetImageBuffer(sample));
}
-(void)stream:(SCStream*)stream didStopWithError:(NSError*)error {if(!slot->stopped)slot->error=-32;}
@end

namespace {
class Capture {
public:
    Capture(NrMacDisplay display,const nr::EncoderSettings& settings,std::shared_ptr<nr::AudioFifo> audio,std::shared_ptr<nr::MediaWake> wake):display_(display){
        @autoreleasepool {
            if(!(nr_mac_permissions()&1))throw std::runtime_error("Screen Recording permission is required");
            output_=[NRCaptureOutput new];output_->slot=std::make_shared<FrameSlot>();
            output_->slot->wake=std::move(wake);
            output_->slot->width=settings.width;output_->slot->height=settings.height;output_->slot->audio=audio;output_->slot->codec=settings.codec;
            dispatch_semaphore_t ready=dispatch_semaphore_create(0);
            __block SCDisplay* target=nil;
            [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
                completionHandler:^(SCShareableContent* content,NSError* error){
                    if(!error)for(SCDisplay* d in content.displays)if(d.displayID==display.id){target=d;break;}
                    dispatch_semaphore_signal(ready);
                }];
            if(dispatch_semaphore_wait(ready,dispatch_time(DISPATCH_TIME_NOW,5*NSEC_PER_SEC))||!target)
                throw std::runtime_error("Approved display is not available to ScreenCaptureKit");
            SCContentFilter* filter=[[SCContentFilter alloc]initWithDisplay:target excludingWindows:@[]];
            SCStreamConfiguration* config=[SCStreamConfiguration new];
            if(nr::IsHdr(settings.codec)){
#if defined(__arm64__)
                if(@available(macOS 15.0,*)){
                    config=[SCStreamConfiguration streamConfigurationWithPreset:SCStreamConfigurationPresetCaptureHDRStreamCanonicalDisplay];
                    config.colorSpaceName=kCGColorSpaceITUR_2100_PQ;
                    config.colorMatrix=kCVImageBufferYCbCrMatrix_ITU_R_2020;
                }else throw std::runtime_error("HDR capture requires macOS 15 or newer");
#else
                throw std::runtime_error("HDR capture requires Apple Silicon");
#endif
            }else if(nr::Is444(settings.codec))config.colorSpaceName=kCGColorSpaceITUR_709;
            config.width=settings.width;config.height=settings.height;
            config.pixelFormat=nr::mac::CaptureFormat(settings.codec);
            config.minimumFrameInterval=CMTimeMake(1,settings.fps);
            config.queueDepth=3;config.showsCursor=YES;config.capturesAudio=audio!=nullptr;
            if(audio){config.sampleRate=nr::AudioRate;config.channelCount=nr::AudioChannels;config.excludesCurrentProcessAudio=YES;}
            if(@available(macOS 14.0,*))config.captureResolution=SCCaptureResolutionBest;
            stream_=[[SCStream alloc]initWithFilter:filter configuration:config delegate:output_];
            queue_=dispatch_queue_create("org.nremote.capture",DISPATCH_QUEUE_SERIAL);
            NSError* error=nil;
            if(![stream_ addStreamOutput:output_ type:SCStreamOutputTypeScreen sampleHandlerQueue:queue_ error:&error])
                throw std::runtime_error("Cannot add ScreenCaptureKit output");
            if(audio){
                audio_queue_=dispatch_queue_create("org.nremote.audio",DISPATCH_QUEUE_SERIAL);
                if(![stream_ addStreamOutput:output_ type:SCStreamOutputTypeAudio sampleHandlerQueue:audio_queue_ error:&error])
                    throw std::runtime_error("Cannot add ScreenCaptureKit audio output");
            }
            dispatch_semaphore_t started=dispatch_semaphore_create(0);
            __block BOOL ok=NO;
            [stream_ startCaptureWithCompletionHandler:^(NSError* error){ok=error==nil;dispatch_semaphore_signal(started);}];
            if(dispatch_semaphore_wait(started,dispatch_time(DISPATCH_TIME_NOW,5*NSEC_PER_SEC))||!ok){
                output_->slot->stopped=true;[stream_ stopCaptureWithCompletionHandler:nil];
                throw std::runtime_error("ScreenCaptureKit capture did not start");
            }
        }
    }
    ~Capture(){
        @autoreleasepool {
            if(output_)output_->slot->stopped=true;
            if(stream_){
                dispatch_semaphore_t done=dispatch_semaphore_create(0);
                [stream_ stopCaptureWithCompletionHandler:^(NSError* error){dispatch_semaphore_signal(done);}];
                dispatch_semaphore_wait(done,dispatch_time(DISPATCH_TIME_NOW,3*NSEC_PER_SEC));
                [stream_ removeStreamOutput:output_ type:SCStreamOutputTypeScreen error:nil];
                if(audio_queue_)[stream_ removeStreamOutput:output_ type:SCStreamOutputTypeAudio error:nil];
            }
        }
    }
    CVPixelBufferRef Latest(uint64_t& version,uint64_t known,bool repeat,bool wait){return output_->slot->Latest(version,known,repeat,wait);}
    int32_t Error(){return output_->slot->error.load();}
    int32_t AudioError(){return output_->slot->audio_error.load();}
    bool Current(){return (nr_mac_permissions()&1)&&nr_same_display(display_);}
private:
    NrMacDisplay display_{};
    __strong NRCaptureOutput* output_;
    __strong SCStream* stream_;
    dispatch_queue_t queue_,audio_queue_=nullptr;
};

// Decode reference frames in order, but never wait for the compositor on
// the decoder thread. Ownership of each CVPixelBuffer crosses this one-slot
// mailbox exactly once; superseded decoded images are safe to discard.
struct DecodedImage {
    CVPixelBufferRef frame=nullptr;
    nr::MediaClock::time_point received{},decoded{};
    DecodedImage()=default;
    DecodedImage(CVPixelBufferRef f,nr::MediaClock::time_point r,nr::MediaClock::time_point d):frame(f),received(r),decoded(d){}
    DecodedImage(const DecodedImage&)=delete;
    DecodedImage& operator=(const DecodedImage&)=delete;
    DecodedImage(DecodedImage&& x)noexcept:frame(std::exchange(x.frame,nullptr)),received(x.received),decoded(x.decoded){}
    DecodedImage& operator=(DecodedImage&& x)noexcept{
        if(this!=&x){if(frame)CVPixelBufferRelease(frame);frame=std::exchange(x.frame,nullptr);received=x.received;decoded=x.decoded;}return *this;
    }
    ~DecodedImage(){if(frame)CVPixelBufferRelease(frame);}
};
class DisplayMailbox {
public:
    explicit DisplayMailbox(nr::MediaTiming& timing):timing_(timing){}
    void Put(DecodedImage image){
        {std::lock_guard lock(mutex_);if(closed_)return;if(next_.frame)timing_.Superseded();next_=std::move(image);}
        ready_.notify_one();
    }
    bool Take(DecodedImage& result){
        std::unique_lock lock(mutex_);ready_.wait_for(lock,20ms,[&]{return closed_||next_.frame;});
        if(closed_)return false;
        result=std::move(next_);return true;
    }
    void Clear(){std::lock_guard lock(mutex_);if(next_.frame)timing_.Superseded();next_={};}
    void Close(){{std::lock_guard lock(mutex_);closed_=true;next_={};}ready_.notify_all();}
private:
    nr::MediaTiming& timing_;
    std::mutex mutex_;std::condition_variable ready_;
    DecodedImage next_;bool closed_=false;
};
struct PresentationCounters {
    nr::MediaTiming timing;
    std::atomic<uint64_t> presented{0};
};

class Renderer {
public:
    explicit Renderer(NrMacVideoView* view,nr::VideoCodec codec):view_(view){
        if(!view||!view->layer.device)throw std::runtime_error("Missing Metal video surface");
        color_=CGColorSpaceCreateWithName(nr::IsHdr(codec)?kCGColorSpaceExtendedLinearSRGB:kCGColorSpaceSRGB);
        if(!color_)throw std::runtime_error("Missing video output colour space");
        context_=[CIContext contextWithMTLDevice:view->layer.device options:@{kCIContextCacheIntermediates:@NO,
            kCIContextWorkingColorSpace:(__bridge id)color_,kCIContextWorkingFormat:@(kCIFormatRGBAh)}];
        queue_=[view->layer.device newCommandQueue];
        if(!context_||!queue_||!color_){if(color_)CGColorSpaceRelease(color_);throw std::runtime_error("Metal renderer creation failed");}
    }
    ~Renderer(){if(color_)CGColorSpaceRelease(color_);}
    bool Render(const DecodedImage& decoded,const nr::EncoderSettings& settings,
                const std::shared_ptr<PresentationCounters>& counters){
        const auto present_start=nr::MediaClock::now();
        const CFTimeInterval host_start=CACurrentMediaTime();
        auto buffer=decoded.frame;
        @autoreleasepool {
            if(nr::IsHdr(settings.codec)&&!view_->hdrAvailable)throw std::runtime_error("HDR presentation display is unavailable");
            if(!view_->visible||!view_->width||!view_->height)return false;
            auto presentation=view_->presentation;
            NrMacViewport view{};uint64_t revision=0;
            if(!presentation->Requested(view,revision))return false;
            const auto drawable_start=nr::MediaClock::now();
            auto drawable=[view_->layer nextDrawable];if(!drawable)return false;
            const auto render_start=nr::MediaClock::now();
            counters->timing.Observe(nr::MediaStage::DrawableWait,drawable_start,render_start);
            const uint32_t w=uint32_t(drawable.texture.width),h=uint32_t(drawable.texture.height);
            if(!w||!h||w>16384||h>16384)return false;
            int sl=0,st=0,sr=settings.width,sb=settings.height,dl=0,dt=0,dr=w,db=h;
            if(view.width==w&&view.height==h&&view.frame_width==settings.width&&view.frame_height==settings.height&&
                view.source_left>=0&&view.source_top>=0&&view.source_right<=sr&&view.source_bottom<=sb&&
                view.source_left<view.source_right&&view.source_top<view.source_bottom&&
                view.dest_left>=0&&view.dest_top>=0&&view.dest_right<=int(w)&&view.dest_bottom<=int(h)&&
                view.dest_left<view.dest_right&&view.dest_top<view.dest_bottom){
                sl=view.source_left;st=view.source_top;sr=view.source_right;sb=view.source_bottom;
                dl=view.dest_left;dt=view.dest_top;dr=view.dest_right;db=view.dest_bottom;
            }else return false; // Never present a fallback layout that input cannot identify.
            CIImage* image=[CIImage imageWithCVPixelBuffer:buffer];
            CGRect extent=image.extent;
            if(extent.size.width<settings.width||extent.size.height<settings.height)return false;
            CGRect crop=CGRectMake(extent.origin.x+sl,CGRectGetMaxY(extent)-sb,sr-sl,sb-st);
            if(!CGRectEqualToRect(extent,crop))image=[image imageByCroppingToRect:crop];
            const double sx=double(dr-dl)/(sr-sl),sy=double(db-dt)/(sb-st);
            const auto transform=CGAffineTransformMake(sx,0,0,sy,dl-crop.origin.x*sx,h-db-crop.origin.y*sy);
            if(!CGAffineTransformIsIdentity(transform))image=[image imageByApplyingTransform:transform];
            CGRect bounds=CGRectMake(0,0,w,h);
            if(dl||dt||dr!=int(w)||db!=int(h)){
                CIImage* black=[[CIImage imageWithColor:[CIColor colorWithRed:0 green:0 blue:0 alpha:1]] imageByCroppingToRect:bounds];
                image=[[image imageByCompositingOverImage:black] imageByCroppingToRect:bounds];
            }
            id<MTLCommandBuffer> command=[queue_ commandBuffer];
            if(!command)return false;
            [context_ render:image toMTLTexture:drawable.texture commandBuffer:command bounds:bounds colorSpace:color_];
            const auto received=decoded.received;
            // Capture shared ownership, not the session/view pointer:
            // presentation callbacks may outlive the render worker.
            auto measured=counters;
            [drawable addPresentedHandler:^(id<MTLDrawable> shown){
                if(shown.presentedTime>0){
                    presentation->Presented(view,revision);
                    const auto notified=nr::MediaClock::now();
                    const auto displayed=shown.presentedTime;
                    // Metal reports the host time of the actual on-screen
                    // presentation, not the (possibly deferred) callback.
                    // Pair CACurrentMediaTime with the local steady clock at
                    // render start; never compare machine clocks.
                    if(displayed>=host_start&&displayed<=CACurrentMediaTime()){
                        const auto actual=present_start+std::chrono::duration_cast<nr::MediaClock::duration>(
                            std::chrono::duration<double>(displayed-host_start));
                        measured->timing.Observe(nr::MediaStage::Present,present_start,actual);
                        measured->timing.Observe(nr::MediaStage::ArrivalToPresent,received,actual);
                        measured->timing.Observe(nr::MediaStage::CallbackDelay,actual,notified);
                    }
                    ++measured->presented;
                }
            }];
            [command presentDrawable:drawable];[command commit];[command waitUntilCompleted];
            if(command.status==MTLCommandBufferStatusError)throw std::runtime_error("Metal render command failed");
            counters->timing.Observe(nr::MediaStage::RenderWork,render_start);
            return true;
        }
    }
private:
    NrMacVideoView* view_;
    __strong CIContext* context_;
    __strong id<MTLCommandQueue> queue_;
    CGColorSpaceRef color_=nullptr;
};

bool valid(const NrMacMediaInfo& info){
    return info.width>=32&&info.height>=32&&info.width<=8192&&info.height<=8192&&
        !(info.width&1)&&!(info.height&1)&&info.fps>=1&&info.fps<=144&&
        info.bitrate>=1000000&&info.bitrate<=150000000&&info.audio<=1&&info.codec<=3;
}
}
struct NrMacMedia {
    std::shared_ptr<nr::RtcPeer> peer;
    nr::EncoderSettings settings{};
    std::unique_ptr<nr::mac::Encoder> encoder;
    std::unique_ptr<Capture> capture;
    NrMacVideoView* view=nullptr;
    std::thread worker,audio_worker;
    std::shared_ptr<nr::AudioFifo> audio_fifo;
    nr::AudioCounters audio_counters;
    std::atomic<bool> muted{false};
    bool audio=false;
    std::atomic<bool> stop{false};
    std::atomic<int32_t> error{0};
    std::atomic<uint64_t> processed{0};
    std::shared_ptr<PresentationCounters> counters=std::make_shared<PresentationCounters>();
    std::shared_ptr<nr::MediaWake> wake=std::make_shared<nr::MediaWake>();
    ~NrMacMedia(){stop=true;wake->Notify();if(audio_worker.joinable())audio_worker.join();if(worker.joinable())worker.join();capture.reset();encoder.reset();if(peer)peer->Close();}
    bool Running()const{return !stop&&!error&&!peer->Failed();}
};
namespace {
bool wait_peer(NrMacMedia& media){
    auto deadline=std::chrono::steady_clock::now()+20s;
    while(media.Running()&&!media.peer->IsOpen()){
        if(std::chrono::steady_clock::now()>deadline){media.error=-10;return false;}
        std::this_thread::sleep_for(10ms);
    }
    return media.Running();
}
void audio_host_worker(NrMacMedia& media,std::unique_ptr<nr::AudioSender> sender){
    try{
        while(!media.stop&&!media.peer->Failed()){
            if(auto error=media.capture->AudioError()){media.audio_counters.error=error;return;}
            sender->Tick(*media.peer,*media.audio_fifo,media.audio_counters);
            std::this_thread::sleep_for(2ms);
        }
    }catch(...){media.audio_counters.error=-44;}
}
void host_worker(NrMacMedia& media){
    @autoreleasepool {
        try{
            if(!wait_peer(media))return;
            auto start=std::chrono::steady_clock::now(),lastCheck=start,lastOpen=start;
            nr::FramePacer pacer(media.settings.fps,start);
            nr::EncodeTiming encode_timing;
            bool idr=true;uint64_t lastRevision=0;
            while(media.Running()){
                @autoreleasepool {
                    const auto epoch=media.wake->Epoch();
                    auto now=std::chrono::steady_clock::now();
                    if(media.capture->Error()||media.encoder->Error()){media.error=-11;return;}
                    if(now-lastCheck>500ms){if(!media.capture->Current()){media.error=-12;return;}lastCheck=now;}
                    if(!media.peer->IsOpen()){if(now-lastOpen>5s){media.error=-13;return;}std::this_thread::sleep_for(5ms);continue;}
                    lastOpen=now;
                    nr::EncodedAccessUnit packet;
                    for(int i=0;i<8&&media.encoder->Poll(packet);++i){
                        encode_timing.Output(packet.pts_100ns,media.counters->timing);
                        const auto sent=nr::MediaClock::now();
                        if(!media.peer->Send(std::move(packet)))idr=true;else ++media.processed;
                        media.counters->timing.Observe(nr::MediaStage::Send,sent);
                    }
                    now=std::chrono::steady_clock::now();
                    if(pacer.Ready(now)){
                        idr|=media.peer->TakeKeyframeRequest();
                        const auto source_start=nr::MediaClock::now();
                        uint64_t version=0;
                        const bool repeat=idr||pacer.RepeatDue(now);
                        if(auto frame=media.capture->Latest(version,lastRevision,repeat,false)){
                            now=nr::MediaClock::now();
                            int64_t pts=std::chrono::duration_cast<std::chrono::nanoseconds>(now-start).count()/100;
                            if(media.encoder->Submit(frame,pts,idr)){
                                pacer.Submitted(now);lastRevision=version;idr=false;
                                media.counters->timing.Observe(nr::MediaStage::Capture,source_start,now);
                                encode_timing.Accepted(pts,source_start);
                            }
                            CVPixelBufferRelease(frame);
                        }
                    }
                    const auto cadence=pacer.UntilReady(nr::MediaClock::now());
                    const auto maximum=nr::MediaClock::duration(20ms);
                    // Wake on changed pixels or completed output; a bounded
                    // deadline still handles idle repeats, recovery and stop.
                    media.wake->Wait(epoch,cadence>nr::MediaClock::duration::zero()?std::min(cadence,maximum):maximum);
                }
            }
            if(!media.stop)media.error=-13;
        }catch(...){media.error=-14;}
    }
}
void view_worker(NrMacMedia& media){
    @autoreleasepool {
        try{
            auto decoder=std::make_unique<nr::mac::Decoder>(media.settings);
            DisplayMailbox mailbox(media.counters->timing);
            std::thread render_worker([&]{
                @autoreleasepool {
                    try{
                        Renderer renderer(media.view,media.settings.codec);
                        while(media.Running()){
                            DecodedImage frame;
                            if(!mailbox.Take(frame))break;
                            if(!frame.frame)continue;
                            media.counters->timing.Observe(nr::MediaStage::DisplayQueue,frame.decoded);
                            renderer.Render(frame,media.settings,media.counters);
                        }
                    }catch(...){media.error=-22;}
                }
            });
            // Close/wake before joining, including decoder exceptions.
            struct RenderJoin {
                DisplayMailbox& box;std::thread& worker;
                ~RenderJoin(){box.Close();if(worker.joinable())worker.join();}
            } join{mailbox,render_worker};
            if(!wait_peer(media))return;
            media.peer->RequestKeyframe();auto lastOpen=std::chrono::steady_clock::now(),lastReset=lastOpen-10s;
            while(media.Running()){
                @autoreleasepool {
                    auto now=std::chrono::steady_clock::now();
                    if(media.peer->IsOpen())lastOpen=now;else if(now-lastOpen>5s){media.error=-20;return;}
                    nr::EncodedAccessUnit packet;
                    if(!media.peer->Receive(packet,20ms))continue;
                    auto begin=nr::MediaClock::now();
                    media.counters->timing.Observe(nr::MediaStage::ReceiveQueue,packet.received_at,begin);
                    if(!decoder->Submit(packet)){
                        if(now-lastReset<1s){media.error=-21;return;}
                        lastReset=now;mailbox.Clear();media.peer->ResetReceive();decoder=std::make_unique<nr::mac::Decoder>(media.settings);continue;
                    }
                    auto decoded=nr::MediaClock::now();
                    media.counters->timing.Observe(nr::MediaStage::Decode,begin,decoded);
                    int64_t output_pts=0;
                    if(auto frame=decoder->Take(&output_pts))
                        mailbox.Put(DecodedImage(frame,output_pts==packet.pts_100ns?packet.received_at:nr::MediaClock::time_point{},decoded));
                }
            }
            if(!media.stop&&!media.error)media.error=-20;
        }catch(...){media.error=-22;}
    }
}
}
int32_t nr_mac_media_host(uint32_t display,const char* local,const char* remote,const NrMacMediaInfo* info,NrMacMedia** result){
    if(!result||!local||!remote||!info||!valid(*info))return -1;*result=nullptr;
    @autoreleasepool {
        try{
            NrMacDisplay actual{};
            if(!nr_read_display(display,actual)||actual.width!=info->width||actual.height!=info->height)return -2;
            auto media=std::make_unique<NrMacMedia>();
            media->settings={info->width,info->height,info->fps,info->bitrate,static_cast<nr::VideoCodec>(info->codec)};
            media->audio=info->audio!=0;media->peer=nr::RtcPeer::Create(true,local,remote,media->audio,media->settings.codec);
            media->encoder=std::make_unique<nr::mac::Encoder>(media->settings,media->wake);
            if(media->audio)media->audio_fifo=std::make_shared<nr::AudioFifo>();
            if(nr::IsHdr(media->settings.codec)&&!nr_mac_display_hdr(display))return -4;
            media->capture=std::make_unique<Capture>(actual,media->settings,media->audio_fifo,media->wake);
            // Verify the actual capture format before accepting a colour profile.
            auto until=std::chrono::steady_clock::now()+3s;
            for(;;){
                if(media->capture->Error()||std::chrono::steady_clock::now()>until)return -5;
                uint64_t version=0;
                if(auto frame=media->capture->Latest(version,0,false,true)){CVPixelBufferRelease(frame);break;}
            }
            if(media->audio)media->audio_worker=std::thread(audio_host_worker,std::ref(*media),std::make_unique<nr::AudioSender>());
            media->worker=std::thread(host_worker,std::ref(*media));*result=media.release();return 0;
        }catch(...){return -3;}
    }
}
int32_t nr_mac_media_view(NrMacVideoView* view,const char* local,const char* remote,const NrMacMediaInfo* info,NrMacMedia** result){
    if(!result||!view||!local||!remote||!info||!valid(*info))return -1;*result=nullptr;
    try{
        if(nr_mac_ui_video_colour(view,nr::IsHdr(static_cast<nr::VideoCodec>(info->codec))?1u:0u)!=0)return -4;
        auto media=std::make_unique<NrMacMedia>();media->view=view;
        view->presentation->Invalidate();
        media->settings={info->width,info->height,info->fps,info->bitrate,static_cast<nr::VideoCodec>(info->codec)};
        media->audio=info->audio!=0;media->peer=nr::RtcPeer::Create(false,local,remote,media->audio,media->settings.codec);
        if(media->audio)media->audio_worker=std::thread(nr::mac::AudioOutputWorker,std::ref(*media->peer),
            std::ref(media->stop),std::ref(media->muted),std::ref(media->audio_counters));
        media->worker=std::thread(view_worker,std::ref(*media));*result=media.release();return 0;
    }catch(...){return -3;}
}
int32_t nr_mac_media_local(NrMacMedia* media,char* output,uint32_t capacity,uint32_t* written){
    if(!media||!output||!written||capacity<65536)return -1;*written=0;
    try{auto s=media->peer->LocalDescription(5s);if(s.size()+1>capacity)return -2;
        memcpy(output,s.data(),s.size());output[s.size()]=0;*written=uint32_t(s.size());return 0;}catch(...){return -3;}
}
int32_t nr_mac_media_remote(NrMacMedia* media,const char* sdp,uint32_t length){
    if(!media||!sdp||!length||length>65536)return -1;
    try{media->peer->SetRemoteDescription(std::string(sdp,length));return 0;}catch(...){return -3;}
}
int32_t nr_mac_media_stats(NrMacMedia* media,NrMacMediaStats* stats){
    if(!media||!stats)return -1;stats->error=media->error.load();
    stats->state=stats->error||media->peer->Failed()?2u:media->peer->IsOpen()?1u:0u;
    stats->frames=media->peer->Frames();stats->bytes=media->peer->Bytes();stats->dropped=media->peer->Drops();stats->processed=media->view?media->counters->presented.load():media->processed.load();return 0;
}
int32_t nr_mac_media_timing(NrMacMedia* media,NrMediaTiming* timing){
    if(!media||!timing)return -1;*timing=media->counters->timing.Snapshot();return 0;
}
int32_t nr_mac_media_viewport(NrMacMedia* media,const NrMacViewport* viewport){
    if(!media||!viewport||!media->view)return -1;media->view->presentation->Request(*viewport);return 0;
}
namespace {
// A generic HEVC hardware flag does not establish support for Range Extensions.
// Probe each advanced profile once with generated pixels and the strict decoder.
bool advanced_codec(nr::VideoCodec codec){
    static std::once_flag flags[2];static bool results[2]={false,false};
    unsigned index=nr::IsHdr(codec)?1u:0u;
    std::call_once(flags[index],[&]{
        @autoreleasepool {
            try{
                nr::EncoderSettings s{640,480,60,10000000,codec};
                nr::mac::Encoder encoder(s);nr::mac::Decoder decoder(s);
                CVPixelBufferRef raw=nullptr;
                NSDictionary* attrs=@{(__bridge id)kCVPixelBufferIOSurfacePropertiesKey:@{},(__bridge id)kCVPixelBufferMetalCompatibilityKey:@YES};
                if(CVPixelBufferCreate(kCFAllocatorDefault,s.width,s.height,nr::mac::CaptureFormat(codec),(__bridge CFDictionaryRef)attrs,&raw)!=kCVReturnSuccess)return;
                struct Guard{CVPixelBufferRef frame;~Guard(){CVPixelBufferRelease(frame);}} guard{raw};
                if(CVPixelBufferLockBaseAddress(raw,0)!=kCVReturnSuccess)return;
                if(nr::IsHdr(codec)){
                    for(size_t p=0;p<CVPixelBufferGetPlaneCount(raw);++p){
                        auto base=static_cast<uint16_t*>(CVPixelBufferGetBaseAddressOfPlane(raw,p));
                        auto count=CVPixelBufferGetBytesPerRowOfPlane(raw,p)*CVPixelBufferGetHeightOfPlane(raw,p)/2;
                        std::fill(base,base+count,uint16_t((p?512:700)<<6));
                    }
                }else{
                    auto base=static_cast<uint8_t*>(CVPixelBufferGetBaseAddress(raw));
                    std::memset(base,128,CVPixelBufferGetBytesPerRow(raw)*s.height);
                }
                CVPixelBufferUnlockBaseAddress(raw,0);
                if(nr::IsHdr(codec))nr::mac::SetColourAttachments(raw,codec);
                auto until=std::chrono::steady_clock::now()+2s;
                unsigned sent=0;
                while(std::chrono::steady_clock::now()<until&&!encoder.Error()&&!decoder.Error()){
                    if(sent<8&&encoder.Submit(raw,int64_t(sent)*166667,sent==0))++sent;
                    nr::EncodedAccessUnit packet;
                    while(encoder.Poll(packet)){
                        if(!decoder.Submit(packet))return;
                        if(auto image=decoder.Take()){
                            results[index]=CVPixelBufferGetPixelFormatType(image)==nr::mac::DecodeFormat(codec);
                            CVPixelBufferRelease(image);return;
                        }
                    }
                    std::this_thread::sleep_for(8ms);
                }
            }catch(...){}
        }
    });return results[index];
}
}
uint32_t nr_mac_media_codec(uint32_t encode,uint32_t value,uint32_t width,uint32_t height,uint32_t display){
    auto codec=static_cast<nr::VideoCodec>(value);
    if(encode>1||!nr::IsHevc(codec))return 0;
    if(!VTIsHardwareDecodeSupported(kCMVideoCodecType_HEVC))return 0;
    if((nr::Is444(codec)||nr::IsHdr(codec))&&!advanced_codec(codec))return 0;
    if(!encode)return 1;
    if(width<32||height<32||width>8192||height>8192||(width&1)||(height&1))return 0;
    if(nr::IsHdr(codec)){
#if defined(__arm64__)
        if(@available(macOS 15.0,*)){if(!nr_mac_display_hdr(display))return 0;}else return 0;
#else
        return 0;
#endif
    }
    try{nr::mac::Encoder test({width,height,60,20000000,codec});return 1;}catch(...){return 0;}
}
int32_t nr_mac_media_audio_probe(uint32_t capture){
    if(capture>1)return -1;
    return (capture?(nr_mac_permissions()&1)!=0:nr::mac::AudioOutputAvailable())?0:-2;
}
int32_t nr_mac_media_audio_stats(NrMacMedia* media,NrMacAudioStats* stats){
    if(!media||!stats)return -1;*stats={};if(!media->audio)return 0;
    auto& c=media->audio_counters;stats->muted=media->muted?1:0;stats->error=c.error;
    stats->packets=c.packets;stats->concealed=c.concealed;stats->dropped=c.dropped+media->peer->AudioDrops();
    stats->state=stats->error?3u:media->peer->AudioOpen()&&c.Recent()?2u:1u;
    return 0;
}
int32_t nr_mac_media_audio_mute(NrMacMedia* media,uint32_t muted){
    if(!media||!media->view||muted>1)return -1;media->muted=muted!=0;return 0;
}
void nr_mac_media_close(NrMacMedia* media){delete media;}
