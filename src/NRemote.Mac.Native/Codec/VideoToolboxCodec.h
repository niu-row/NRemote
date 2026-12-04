#pragma once
#import <VideoToolbox/VideoToolbox.h>
#include "../../NRemote.Media/Codec/VideoTypes.h"
#include "../../NRemote.Media/Timing/MediaWake.h"
#include <atomic>
#include <mutex>
#include <deque>
#include <vector>
#include <memory>

namespace nr::mac {
inline OSType CaptureFormat(VideoCodec codec){
    return Is444(codec)?kCVPixelFormatType_32BGRA:IsHdr(codec)?kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange:kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange;
}
inline OSType DecodeFormat(VideoCodec codec){
    return Is444(codec)?kCVPixelFormatType_444YpCbCr10BiPlanarVideoRange:CaptureFormat(codec);
}
bool HdrImage(CVPixelBufferRef image);
void SetColourAttachments(CVPixelBufferRef image,VideoCodec codec);

class Encoder {
public:
    explicit Encoder(const EncoderSettings& settings,std::shared_ptr<MediaWake> wake={});
    ~Encoder();
    Encoder(const Encoder&)=delete;
    Encoder& operator=(const Encoder&)=delete;
    bool Submit(CVPixelBufferRef frame,int64_t pts,bool force);
    bool Poll(EncodedAccessUnit& packet);
    bool Idle();
    int Error()const noexcept{return error_.load();}
private:
    static void Callback(void*,void*,OSStatus,VTEncodeInfoFlags,CMSampleBufferRef);
    void Output(OSStatus,VTEncodeInfoFlags,CMSampleBufferRef);
    std::shared_ptr<MediaWake> wake_;
    VTCompressionSessionRef session_=nullptr;
    EncoderSettings settings_{};
    std::mutex mutex_;
    std::deque<EncodedAccessUnit> queue_;
    size_t bytes_=0;
    std::atomic<int> error_{0};
    std::atomic<unsigned> pending_{0};
    std::atomic<bool> idr_{true};
};
class Decoder {
public:
    explicit Decoder(const EncoderSettings& settings):settings_(settings){}
    ~Decoder();
    Decoder(const Decoder&)=delete;
    Decoder& operator=(const Decoder&)=delete;
    bool Submit(EncodedAccessUnit& packet);
    CVPixelBufferRef Take(int64_t* pts=nullptr); // caller owns the returned reference
    int Error()const noexcept{return error_.load();}
private:
    static void Callback(void*,void*,OSStatus,VTDecodeInfoFlags,CVImageBufferRef,CMTime,CMTime);
    void Output(OSStatus,CVImageBufferRef,CMTime);
    void Rebuild();
    void Close() noexcept;
    EncoderSettings settings_{};
    CMVideoFormatDescriptionRef format_=nullptr;
    VTDecompressionSessionRef session_=nullptr;
    std::vector<uint8_t> vps_,sps_,pps_;
    std::mutex mutex_;
    CVPixelBufferRef latest_=nullptr;
    int64_t latest_pts_=0;
    std::atomic<int> error_{0};
};
}
