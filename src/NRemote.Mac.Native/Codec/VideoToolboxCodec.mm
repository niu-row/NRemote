#import <Foundation/Foundation.h>
#import <CoreVideo/CoreVideo.h>
#import <CoreMedia/CoreMedia.h>
#include "VideoToolboxCodec.h"
#include "../../NRemote.Media/Codec/HevcFormat.h"
#include <stdexcept>
#include <algorithm>
#include <cstring>
#include <string>

namespace nr::mac {
namespace {
void check(OSStatus status,const char* operation){
    if(status!=noErr)throw std::runtime_error(std::string(operation)+": "+std::to_string(status));
}
void property(VTSessionRef s,CFStringRef key,CFTypeRef value){check(VTSessionSetProperty(s,key,value),"VTSessionSetProperty");}
bool hardware(VTSessionRef s,CFStringRef key){
    CFTypeRef value=nullptr;
    auto hr=VTSessionCopyProperty(s,key,kCFAllocatorDefault,&value);
    bool ok=hr==noErr&&value==kCFBooleanTrue;if(value)CFRelease(value);return ok;
}
void append(VideoBytes& dst,const uint8_t* p,size_t size){
    if(!AppendNal(dst,p,size))throw std::runtime_error("Video access unit too large");
}
CMVideoCodecType codec_type(VideoCodec codec){
    if(!ValidCodec(codec))throw std::invalid_argument("Unsupported video codec");
    return IsHevc(codec)?kCMVideoCodecType_HEVC:kCMVideoCodecType_H264;
}
OSStatus parameter_set(VideoCodec codec,CMFormatDescriptionRef format,size_t index,
    const uint8_t** data,size_t* size,size_t* count,int* length){
    return IsHevc(codec)
        ?CMVideoFormatDescriptionGetHEVCParameterSetAtIndex(format,index,data,size,count,length)
        :CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format,index,data,size,count,length);
}
}
bool HdrImage(CVPixelBufferRef image){
    if(!image||CVPixelBufferGetPixelFormatType(image)!=kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange)return false;
    auto eq=[&](CFStringRef key,CFStringRef expected){
        auto value=CVBufferCopyAttachment(image,key,nullptr);
        const bool ok=value&&CFEqual(value,expected);if(value)CFRelease(value);return ok;
    };
    return eq(kCVImageBufferColorPrimariesKey,kCVImageBufferColorPrimaries_ITU_R_2020)&&
        eq(kCVImageBufferTransferFunctionKey,kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ)&&
        eq(kCVImageBufferYCbCrMatrixKey,kCVImageBufferYCbCrMatrix_ITU_R_2020);
}
void SetColourAttachments(CVPixelBufferRef image,VideoCodec codec){
    CVBufferSetAttachment(image,kCVImageBufferColorPrimariesKey,IsHdr(codec)?kCVImageBufferColorPrimaries_ITU_R_2020:kCVImageBufferColorPrimaries_ITU_R_709_2,kCVAttachmentMode_ShouldPropagate);
    CVBufferSetAttachment(image,kCVImageBufferTransferFunctionKey,IsHdr(codec)?kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ:kCVImageBufferTransferFunction_ITU_R_709_2,kCVAttachmentMode_ShouldPropagate);
    CVBufferSetAttachment(image,kCVImageBufferYCbCrMatrixKey,IsHdr(codec)?kCVImageBufferYCbCrMatrix_ITU_R_2020:kCVImageBufferYCbCrMatrix_ITU_R_709_2,kCVAttachmentMode_ShouldPropagate);
}
Encoder::Encoder(const EncoderSettings& settings,std::shared_ptr<MediaWake> wake):wake_(std::move(wake)),settings_(settings){
    @autoreleasepool {
        NSDictionary* spec=@{(__bridge id)kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder:@YES};
        NSDictionary* attrs=@{(__bridge id)kCVPixelBufferPixelFormatTypeKey:@(CaptureFormat(settings.codec)),
            (__bridge id)kCVPixelBufferIOSurfacePropertiesKey:@{}};
        try{
            check(VTCompressionSessionCreate(kCFAllocatorDefault,settings.width,settings.height,codec_type(settings.codec),
                (__bridge CFDictionaryRef)spec,(__bridge CFDictionaryRef)attrs,nullptr,Callback,this,&session_),"Hardware video encoder creation");
            property(session_,kVTCompressionPropertyKey_RealTime,kCFBooleanTrue);
            property(session_,kVTCompressionPropertyKey_AllowFrameReordering,kCFBooleanFalse);
            // Bound lookahead independently of the caller's pending window.
            // A frame may still encode asynchronously, but the compressor
            // cannot silently accumulate a multi-frame delay.
            VTSessionSetProperty(session_,kVTCompressionPropertyKey_MaxFrameDelayCount,(__bridge CFNumberRef)@1);
            if(@available(macOS 15.0,*))
                VTSessionSetProperty(session_,kVTCompressionPropertyKey_SuggestedLookAheadFrameCount,(__bridge CFNumberRef)@0);
            CFStringRef profile=Is444(settings.codec)?CFSTR("HEVC_Main44410_AutoLevel"):
                IsHdr(settings.codec)?kVTProfileLevel_HEVC_Main10_AutoLevel:
                IsHevc(settings.codec)?kVTProfileLevel_HEVC_Main_AutoLevel:kVTProfileLevel_H264_Main_AutoLevel;
            if(Is444(settings.codec)){
                CFDictionaryRef raw=nullptr;
                check(VTSessionCopySupportedPropertyDictionary(session_,&raw),"Reading hardware encoder profiles");
                NSDictionary* props=CFBridgingRelease(raw);
                NSArray* values=props[(__bridge id)kVTCompressionPropertyKey_ProfileLevel][(__bridge id)kVTPropertySupportedValueListKey];
                if(![values containsObject:(__bridge id)profile])throw std::runtime_error("HEVC 4:4:4 10-bit profile not advertised");
            }
            property(session_,kVTCompressionPropertyKey_ProfileLevel,profile);
            if(Is444(settings.codec)||IsHdr(settings.codec)){
                property(session_,kVTCompressionPropertyKey_ColorPrimaries,IsHdr(settings.codec)?kCVImageBufferColorPrimaries_ITU_R_2020:kCVImageBufferColorPrimaries_ITU_R_709_2);
                property(session_,kVTCompressionPropertyKey_TransferFunction,IsHdr(settings.codec)?kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ:kCVImageBufferTransferFunction_ITU_R_709_2);
                property(session_,kVTCompressionPropertyKey_YCbCrMatrix,IsHdr(settings.codec)?kCVImageBufferYCbCrMatrix_ITU_R_2020:kCVImageBufferYCbCrMatrix_ITU_R_709_2);
            }
            property(session_,kVTCompressionPropertyKey_AverageBitRate,(__bridge CFNumberRef)@(settings.bitrate));
            property(session_,kVTCompressionPropertyKey_ExpectedFrameRate,(__bridge CFNumberRef)@(settings.fps));
            property(session_,kVTCompressionPropertyKey_MaxKeyFrameInterval,(__bridge CFNumberRef)@(settings.fps*2));
            property(session_,kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration,(__bridge CFNumberRef)@2);
            check(VTCompressionSessionPrepareToEncodeFrames(session_),"Preparing hardware encoder");
            if(!hardware(session_,kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder))
                throw std::runtime_error("Hardware video encoder was not selected");
        }catch(...){if(session_){VTCompressionSessionInvalidate(session_);CFRelease(session_);session_=nullptr;}throw;}
    }
}
Encoder::~Encoder(){
    if(session_){VTCompressionSessionCompleteFrames(session_,kCMTimeInvalid);VTCompressionSessionInvalidate(session_);CFRelease(session_);}
}
bool Encoder::Submit(CVPixelBufferRef frame,int64_t pts,bool force){
    if(error_||!frame||CVPixelBufferGetWidth(frame)!=settings_.width||CVPixelBufferGetHeight(frame)!=settings_.height)return false;
    if(CVPixelBufferGetPixelFormatType(frame)!=CaptureFormat(settings_.codec)||(IsHdr(settings_.codec)&&!HdrImage(frame))){error_=-3;return false;}
    if(pending_.load()>=3){if(force)idr_=true;return false;}
    @autoreleasepool {
        bool key=idr_.exchange(false)||force;
        NSDictionary* options=key?@{(__bridge id)kVTEncodeFrameOptionKey_ForceKeyFrame:@YES}:nil;
        ++pending_;
        auto result=VTCompressionSessionEncodeFrame(session_,frame,CMTimeMake(pts,10000000),
            CMTimeMake(1,settings_.fps),(__bridge CFDictionaryRef)options,nullptr,nullptr);
        if(result!=noErr){--pending_;error_=result;idr_=true;return false;}
        return true;
    }
}
void Encoder::Callback(void* context,void*,OSStatus status,VTEncodeInfoFlags flags,CMSampleBufferRef sample){
    auto& self=*static_cast<Encoder*>(context);
    try{self.Output(status,flags,sample);}catch(...){self.error_=-1;}
    --self.pending_;
    if(self.wake_)self.wake_->Notify();
}
void Encoder::Output(OSStatus status,VTEncodeInfoFlags flags,CMSampleBufferRef sample){
    if(status!=noErr){error_=status;return;}
    if((flags&kVTEncodeInfo_FrameDropped)||!sample||!CMSampleBufferDataIsReady(sample)){idr_=true;return;}
    EncodedAccessUnit packet;
    auto attachments=CMSampleBufferGetSampleAttachmentsArray(sample,false);
    bool key=true;
    if(attachments&&CFArrayGetCount(attachments)){
        auto dict=(CFDictionaryRef)CFArrayGetValueAtIndex(attachments,0);
        key=!CFDictionaryContainsKey(dict,kCMSampleAttachmentKey_NotSync);
    }
    packet.keyframe=key;
    auto pts=CMSampleBufferGetPresentationTimeStamp(sample);
    packet.pts_100ns=CMTimeConvertScale(pts,10000000,kCMTimeRoundingMethod_Default).value;
    auto format=CMSampleBufferGetFormatDescription(sample);
    int header_length=0;size_t parameter_count=0;
    check(parameter_set(settings_.codec,format,0,nullptr,nullptr,&parameter_count,&header_length),"Video parameters");
    if(header_length!=4||parameter_count<(IsHevc(settings_.codec)?3u:2u)||parameter_count>16)throw std::runtime_error("Unexpected codec configuration");
    if(key)for(size_t i=0;i<parameter_count;++i){
        const uint8_t* parameter=nullptr;size_t length=0;
        check(parameter_set(settings_.codec,format,i,&parameter,&length,nullptr,nullptr),"Video parameter set");
        append(packet.annex_b,parameter,length);
    }
    auto block=CMSampleBufferGetDataBuffer(sample);
    if(!block)throw std::runtime_error("Missing encoded sample");
    size_t length=CMBlockBufferGetDataLength(block);
    if(!length||length>MaxAccessUnit)throw std::runtime_error("Invalid encoded sample size");
    char* contiguous=nullptr;size_t contiguous_length=0;
    const uint8_t* avcc=nullptr;
    std::vector<uint8_t> copied;
    if(CMBlockBufferGetDataPointer(block,0,&contiguous_length,nullptr,&contiguous)==noErr&&
        contiguous&&contiguous_length>=length)avcc=reinterpret_cast<const uint8_t*>(contiguous);
    else{
        copied.resize(length);
        check(CMBlockBufferCopyDataBytes(block,0,length,copied.data()),"Reading compressed access unit");
        avcc=copied.data();
    }
    if(length>MaxAccessUnit-packet.annex_b.size())throw std::runtime_error("Video access unit too large");
    packet.annex_b.reserve(packet.annex_b.size()+length);
    size_t pos=0;
    while(pos+4<=length){
        size_t n=(size_t(avcc[pos])<<24)|(size_t(avcc[pos+1])<<16)|(size_t(avcc[pos+2])<<8)|avcc[pos+3];
        pos+=4;if(!n||n>length-pos)throw std::runtime_error("Invalid AVCC NAL size");
        append(packet.annex_b,avcc+pos,n);pos+=n;
    }
    if(pos!=length)throw std::runtime_error("Incomplete NAL");
    const auto coded=InspectAccessUnit(settings_.codec,packet.annex_b);
    packet.keyframe=coded.keyframe;
    if(packet.keyframe&&!coded.parameter_sets){idr_=true;return;}
    if((Is444(settings_.codec)||IsHdr(settings_.codec))&&!HevcSpsMatches(settings_,packet.annex_b,packet.keyframe))throw std::runtime_error("Unexpected coded colour profile");
    std::lock_guard lock(mutex_);
    if(queue_.size()>=6||bytes_+packet.annex_b.size()>24*1024*1024){
        queue_.clear();bytes_=0;idr_=true;
        if(!packet.keyframe)return;
    }
    bytes_+=packet.annex_b.size();queue_.push_back(std::move(packet));
}
bool Encoder::Idle(){
    if(pending_.load()!=0)return false;
    std::lock_guard lock(mutex_);return queue_.empty();
}
bool Encoder::Poll(EncodedAccessUnit& packet){
    std::lock_guard lock(mutex_);if(queue_.empty())return false;
    packet=std::move(queue_.front());bytes_-=packet.annex_b.size();queue_.pop_front();return true;
}
Decoder::~Decoder(){Close();std::lock_guard lock(mutex_);if(latest_)CVPixelBufferRelease(latest_);}
void Decoder::Close()noexcept{
    if(session_){VTDecompressionSessionWaitForAsynchronousFrames(session_);VTDecompressionSessionInvalidate(session_);CFRelease(session_);session_=nullptr;}
    if(format_){CFRelease(format_);format_=nullptr;}
}
void Decoder::Rebuild(){
    @autoreleasepool {
        Close();
        const uint8_t* sets[]={sps_.data(),pps_.data()};size_t sizes[]={sps_.size(),pps_.size()};
        if(IsHevc(settings_.codec)){
            const uint8_t* hevc_sets[]={vps_.data(),sps_.data(),pps_.data()};
            size_t hevc_sizes[]={vps_.size(),sps_.size(),pps_.size()};
            check(CMVideoFormatDescriptionCreateFromHEVCParameterSets(kCFAllocatorDefault,3,hevc_sets,hevc_sizes,4,nullptr,&format_),"HEVC format");
        }else check(CMVideoFormatDescriptionCreateFromH264ParameterSets(kCFAllocatorDefault,2,sets,sizes,4,&format_),"H.264 format");
        auto dimensions=CMVideoFormatDescriptionGetDimensions(format_);
        if(dimensions.width<int(settings_.width)||dimensions.height<int(settings_.height)||
            dimensions.width>int((settings_.width+15)&~15u)||dimensions.height>int((settings_.height+15)&~15u))
            throw std::runtime_error("Decoded format differs from approved dimensions");
        NSDictionary* spec=@{(__bridge id)kVTVideoDecoderSpecification_RequireHardwareAcceleratedVideoDecoder:@YES};
        NSDictionary* attrs=@{(__bridge id)kCVPixelBufferPixelFormatTypeKey:@(DecodeFormat(settings_.codec)),
            (__bridge id)kCVPixelBufferMetalCompatibilityKey:@YES,(__bridge id)kCVPixelBufferIOSurfacePropertiesKey:@{}};
        VTDecompressionOutputCallbackRecord callback{Callback,this};
        check(VTDecompressionSessionCreate(kCFAllocatorDefault,format_,(__bridge CFDictionaryRef)spec,
            (__bridge CFDictionaryRef)attrs,&callback,&session_),"Hardware video decoder creation");
        if(!hardware(session_,kVTDecompressionPropertyKey_UsingHardwareAcceleratedVideoDecoder))
            throw std::runtime_error("Hardware video decoder was not selected");
        property(session_,kVTDecompressionPropertyKey_RealTime,kCFBooleanTrue);
    }
}
bool Decoder::Submit(EncodedAccessUnit& packet){
    if(error_||packet.annex_b.empty()||packet.annex_b.size()>MaxAccessUnit)return false;
    if((Is444(settings_.codec)||IsHdr(settings_.codec))&&!HevcSpsMatches(settings_,packet.annex_b,packet.keyframe)){error_=-4;return false;}
    bool changed=false;size_t avcc_size=0;bool direct=true;
    bool valid=true;
    VisitNals(packet.annex_b,[&](const uint8_t* data,size_t size){
        if(!valid)return;
        int type=NalType(settings_.codec,data,size);
        if(type<0){valid=false;return;}
        bool hevc=IsHevc(settings_.codec);
        if(hevc?(type>=32&&type<=34):(type==7||type==8)){
            auto& v=hevc?(type==32?vps_:type==33?sps_:pps_):(type==7?sps_:pps_);
            if(size>65536){valid=false;return;}
            if(v.size()!=size||!std::equal(v.begin(),v.end(),data)){v.assign(data,data+size);changed=true;}
        }
        if(size>MaxAccessUnit-4||avcc_size>MaxAccessUnit-4-size){valid=false;return;}
        const auto offset=static_cast<size_t>(data-reinterpret_cast<const uint8_t*>(packet.annex_b.data()));
        if(offset!=avcc_size+4)direct=false;
        avcc_size+=4+size;
    });
    if(!valid||sps_.empty()||pps_.empty()||!avcc_size||(IsHevc(settings_.codec)&&vps_.empty()))return false;
    try{
        if(!session_||changed)Rebuild();
        CMBlockBufferRef block=nullptr;
        struct BlockGuard{CMBlockBufferRef& block;~BlockGuard(){if(block)CFRelease(block);}} guard{block};
        // For a complete four-byte-prefix stream, CoreMedia retains the
        // vector's allocation directly. Its custom release callback owns
        // that allocation even if a downstream decoder retains the sample.
        if(direct&&avcc_size==packet.annex_b.size()){
            auto base=reinterpret_cast<uint8_t*>(packet.annex_b.data());
            VisitNals(packet.annex_b,[&](const uint8_t* data,size_t size){
                auto prefix=base+(data-base)-4;
                const auto n=uint32_t(size);
                prefix[0]=uint8_t(n>>24);prefix[1]=uint8_t(n>>16);prefix[2]=uint8_t(n>>8);prefix[3]=uint8_t(n);
            });
            struct Storage {
                VideoBytes bytes;
                std::atomic<unsigned> owners{2};
                std::atomic<bool> core_released{false};
                void Release(){if(owners.fetch_sub(1)==1)delete this;}
                void ReleaseCore(){if(!core_released.exchange(true))Release();}
            };
            auto storage=new Storage{std::move(packet.annex_b)};
            CMBlockBufferCustomBlockSource source{};
            source.version=kCMBlockBufferCustomBlockSourceVersion;
            source.refCon=storage;
            source.FreeBlock=[](void* ref,void*,size_t){static_cast<Storage*>(ref)->ReleaseCore();};
            auto hr=CMBlockBufferCreateWithMemoryBlock(kCFAllocatorDefault,storage->bytes.data(),avcc_size,
                kCFAllocatorNull,&source,0,avcc_size,0,&block);
            if(hr!=noErr){
                if(block){CFRelease(block);block=nullptr;}
                storage->ReleaseCore();
            }
            storage->Release();
            check(hr,"Wrapping compressed sample");
        }else{
            check(CMBlockBufferCreateWithMemoryBlock(kCFAllocatorDefault,nullptr,avcc_size,kCFAllocatorDefault,nullptr,0,avcc_size,
                kCMBlockBufferAssureMemoryNowFlag,&block),"Allocating compressed sample");
            char* base=nullptr;size_t contiguous=0;
            check(CMBlockBufferGetDataPointer(block,0,&contiguous,nullptr,&base),"Accessing compressed sample");
            if(!base||contiguous<avcc_size)throw std::runtime_error("Noncontiguous compressed buffer");
            auto dst=reinterpret_cast<uint8_t*>(base);
            VisitNals(packet.annex_b,[&](const uint8_t* data,size_t size){
                const auto n=uint32_t(size);
                dst[0]=uint8_t(n>>24);dst[1]=uint8_t(n>>16);dst[2]=uint8_t(n>>8);dst[3]=uint8_t(n);
                std::memcpy(dst+4,data,size);dst+=4+size;
            });
        }
        CMSampleTimingInfo timing{CMTimeMake(1,settings_.fps),CMTimeMake(packet.pts_100ns,10000000),kCMTimeInvalid};
        size_t size=avcc_size;CMSampleBufferRef sample=nullptr;
        auto hr=CMSampleBufferCreateReady(kCFAllocatorDefault,block,format_,1,1,&timing,1,&size,&sample);
        check(hr,"Creating compressed sample");
        VTDecodeInfoFlags flags=0;
        hr=VTDecompressionSessionDecodeFrame(session_,sample,0,nullptr,&flags);CFRelease(sample);
        check(hr,"Decoding video");
        // Both asynchronous and temporal decode flags are clear; the
        // VideoToolbox callback is guaranteed to finish before return.
        return error_.load()==0;
    }catch(...){error_=-1;return false;}
}
void Decoder::Callback(void* context,void*,OSStatus status,VTDecodeInfoFlags,CVImageBufferRef image,CMTime pts,CMTime){
    static_cast<Decoder*>(context)->Output(status,image,pts);
}
void Decoder::Output(OSStatus status,CVImageBufferRef image,CMTime pts){
    if(status!=noErr){error_=status;return;}if(!image)return;
    if(CVPixelBufferGetPixelFormatType(image)!=DecodeFormat(settings_.codec)||(IsHdr(settings_.codec)&&!HdrImage(image))){error_=-3;return;}
    size_t w=CVPixelBufferGetWidth(image),h=CVPixelBufferGetHeight(image);
    if(w<settings_.width||h<settings_.height||w>((settings_.width+15)&~15u)||h>((settings_.height+15)&~15u)){error_=-2;return;}
    std::lock_guard lock(mutex_);if(latest_)CVPixelBufferRelease(latest_);latest_=CVPixelBufferRetain(image);latest_pts_=CMTIME_IS_NUMERIC(pts)?CMTimeConvertScale(pts,10000000,kCMTimeRoundingMethod_Default).value:INT64_MIN;
}
CVPixelBufferRef Decoder::Take(int64_t* pts){std::lock_guard lock(mutex_);auto result=latest_;if(pts)*pts=latest_pts_;latest_=nullptr;return result;}
}
