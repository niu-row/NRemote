#import <Foundation/Foundation.h>
#include "../../src/NRemote.Mac.Native/Codec/VideoToolboxCodec.h"
#include <chrono>
#include <thread>
#include <iostream>
#include <cstring>
#include <stdexcept>
#include <cmath>

int main(){
    @autoreleasepool {
        try{
            for(auto codec:{nr::VideoCodec::H264Main,nr::VideoCodec::HevcMain,nr::VideoCodec::Hevc444,nr::VideoCodec::HevcHdr10})for(auto size:{std::pair{1920,1080},std::pair{3840,2160}}){
                nr::EncoderSettings settings{uint32_t(size.first),uint32_t(size.second),60,100000000,codec};
                nr::mac::Encoder encoder(settings);nr::mac::Decoder decoder(settings);
                CVPixelBufferRef frame=nullptr;
                NSDictionary* attrs=@{(__bridge id)kCVPixelBufferIOSurfacePropertiesKey:@{},(__bridge id)kCVPixelBufferMetalCompatibilityKey:@YES};
                if(CVPixelBufferCreate(kCFAllocatorDefault,settings.width,settings.height,nr::mac::CaptureFormat(codec),
                    (__bridge CFDictionaryRef)attrs,&frame)!=kCVReturnSuccess)throw std::runtime_error("Synthetic pixel buffer failed");
                CVPixelBufferLockBaseAddress(frame,0);
                if(nr::Is444(codec)){
                    auto base=static_cast<uint8_t*>(CVPixelBufferGetBaseAddress(frame));
                    auto stride=CVPixelBufferGetBytesPerRow(frame);
                    for(unsigned y=0;y<settings.height;++y){
                        auto row=reinterpret_cast<uint32_t*>(base+y*stride);
                        for(unsigned x=0;x<settings.width;++x)row[x]=x&1?0xffff0000u:0xff0000ffu;
                    }
                }else if(nr::IsHdr(codec)){
                    for(size_t p=0;p<CVPixelBufferGetPlaneCount(frame);++p){
                        auto base=static_cast<uint16_t*>(CVPixelBufferGetBaseAddressOfPlane(frame,p));
                        auto stride=CVPixelBufferGetBytesPerRowOfPlane(frame,p)/2;
                        for(size_t y=0;y<CVPixelBufferGetHeightOfPlane(frame,p);++y)
                            for(size_t x=0;x<stride;++x)base[y*stride+x]=uint16_t((p?512:680+(x%32))<<6);
                    }
                }else for(size_t p=0;p<CVPixelBufferGetPlaneCount(frame);++p)
                    memset(CVPixelBufferGetBaseAddressOfPlane(frame,p),p?128:90,CVPixelBufferGetBytesPerRowOfPlane(frame,p)*CVPixelBufferGetHeightOfPlane(frame,p));
                CVPixelBufferUnlockBaseAddress(frame,0);
                if(nr::IsHdr(codec))nr::mac::SetColourAttachments(frame,codec);
                unsigned sent=0,received=0;auto until=std::chrono::steady_clock::now()+std::chrono::seconds(8);
                while(received<8&&std::chrono::steady_clock::now()<until){
                    if(sent<24&&encoder.Submit(frame,int64_t(sent)*10000000/60,sent==0))++sent;
                    nr::EncodedAccessUnit packet;
                    while(encoder.Poll(packet)){
                        if(!decoder.Submit(packet))throw std::runtime_error("Hardware decoder rejected video profile; error "+std::to_string(decoder.Error()));
                        if(auto image=decoder.Take()){
                            if(nr::Is444(codec)&&received==0){
                                if(CVPixelBufferGetWidthOfPlane(image,1)!=settings.width){CVPixelBufferRelease(image);throw std::runtime_error("Subsampled decoded chroma");}
                                CVPixelBufferLockBaseAddress(image,kCVPixelBufferLock_ReadOnly);
                                auto base=static_cast<uint8_t*>(CVPixelBufferGetBaseAddressOfPlane(image,1));
                                auto row=reinterpret_cast<const uint16_t*>(base+32*CVPixelBufferGetBytesPerRowOfPlane(image,1));
                                unsigned sum=0;for(unsigned x=32;x<224;x+=2)sum+=unsigned(std::abs(int(row[x*2]>>6)-int(row[(x+1)*2]>>6)));
                                CVPixelBufferUnlockBaseAddress(image,kCVPixelBufferLock_ReadOnly);
                                if(sum/96<100){CVPixelBufferRelease(image);throw std::runtime_error("Single-pixel chroma lost");}
                                std::cout<<"Full-resolution chroma delta "<<sum/96<<" / 1023\n";
                            }
                            ++received;CVPixelBufferRelease(image);
                        }
                    }
                    if(encoder.Error()||decoder.Error())throw std::runtime_error("VideoToolbox codec failure "+std::to_string(encoder.Error())+" / "+std::to_string(decoder.Error()));
                    std::this_thread::sleep_for(std::chrono::milliseconds(12));
                }
                CVPixelBufferRelease(frame);
                if(received<8)throw std::runtime_error("Codec probe timed out");
                std::cout<<"PASS Apple hardware "<<(nr::Is444(codec)?"HEVC 44410":nr::IsHdr(codec)?"HEVC Main10 PQ":nr::IsHevc(codec)?"HEVC Main":"H.264 Main")<<" "<<settings.width<<"x"<<settings.height<<": "<<received<<" decoded frames\n";
            }
            return 0;
        }catch(const std::exception& ex){std::cerr<<ex.what()<<"\n";return 1;}
    }
}
