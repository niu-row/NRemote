#pragma once
#include "VideoTypes.h"
#include <algorithm>
#include <cstddef>
#include <cstring>

namespace nr {
inline constexpr bool ValidCodec(VideoCodec codec) noexcept {
    return codec==VideoCodec::H264Main||IsHevc(codec);
}
inline constexpr size_t MaxAccessUnit=16u*1024u*1024u;

// Visit Annex-B NAL units (the same representation on both platforms).
template<class Visitor>
inline void VisitNals(const VideoBytes& data,Visitor&& visitor) {
    const auto* bytes=reinterpret_cast<const uint8_t*>(data.data());
    const auto length=data.size();
    size_t begin=0;bool started=false;
    for(size_t i=0;i+2<length;){
        auto zero=static_cast<const uint8_t*>(std::memchr(bytes+i,0,length-i-2));
        if(!zero)break;
        i=static_cast<size_t>(zero-bytes);
        size_t prefix=0;
        if(!bytes[i]&&!bytes[i+1]){
            if(bytes[i+2]==1)prefix=3;
            else if(i+3<length&&!bytes[i+2]&&bytes[i+3]==1)prefix=4;
        }
        if(!prefix){++i;continue;}
        if(started&&i>begin)visitor(bytes+begin,i-begin);
        begin=i+prefix;started=true;i=begin;
    }
    if(started&&begin<length)visitor(bytes+begin,length-begin);
}
inline int NalType(VideoCodec codec,const uint8_t* p,size_t n) noexcept {
    if(!p||!n||(p[0]&0x80))return -1;
    if(codec==VideoCodec::H264Main)return p[0]&31;
    // HEVC has a two-byte header, layer_id=0 and non-zero temporal_id_plus1.
    if(n<2||(p[0]&1)||(p[1]&0xf8)||!(p[1]&7))return -1;
    return (p[0]>>1)&63;
}
struct AccessUnitInfo {
    bool keyframe=false,parameter_sets=false,picture=false;
};
inline AccessUnitInfo InspectAccessUnit(VideoCodec codec,const VideoBytes& data) {
    AccessUnitInfo result{};
    const bool hevc=IsHevc(codec);
    unsigned sets=0;
    VisitNals(data,[&](const uint8_t* p,size_t n){
        const int type=NalType(codec,p,n);
        if(hevc){
            if(type>=32&&type<=34)sets|=1u<<(type-32);
            result.keyframe|=type>=16&&type<=21;
            result.picture|=type>=0&&type<=31;
        }else{
            if(type==7||type==8)sets|=1u<<(type-7);
            result.keyframe|=type==5;
            result.picture|=type>=1&&type<=5;
        }
    });
    result.parameter_sets=sets==(hevc?7u:3u);
    return result;
}
inline bool RandomAccess(VideoCodec codec,const VideoBytes& data) {
    return InspectAccessUnit(codec,data).keyframe;
}
inline bool ParameterSets(VideoCodec codec,const VideoBytes& data) {
    return InspectAccessUnit(codec,data).parameter_sets;
}
inline bool AppendNal(VideoBytes& out,const uint8_t* p,size_t n) {
    if(!p||!n||n>MaxAccessUnit-4||out.size()>MaxAccessUnit-4-n)return false;
    const auto* bytes=reinterpret_cast<const std::byte*>(p);
    out.insert(out.end(),{std::byte{0},std::byte{0},std::byte{0},std::byte{1}});
    out.insert(out.end(),bytes,bytes+n);return true;
}
inline bool NormalizeAnnexB(const uint8_t* p,size_t n,VideoBytes& out) {
    out.clear();
    if(!p||!n||n>MaxAccessUnit)return false;
    if(n>=3&&!p[0]&&!p[1]&&(p[2]==1||(n>=4&&!p[2]&&p[3]==1))){
        const auto* bytes=reinterpret_cast<const std::byte*>(p);
        out.assign(bytes,bytes+n);return true;
    }
    size_t i=0;
    while(i<n){
        if(n-i<4)return false;
        uint32_t size=(uint32_t(p[i])<<24)|(uint32_t(p[i+1])<<16)|(uint32_t(p[i+2])<<8)|p[i+3];
        i+=4;
        if(size>n-i||!AppendNal(out,p+i,size))return false;
        i+=size;
    }
    return !out.empty();
}
// HEVCDecoderConfigurationRecord (hvcC) may be returned by an encoder MFT
// instead of Annex-B. Parse only bounded arrays of complete parameter sets.
inline bool ReadConfiguration(VideoCodec codec,const uint8_t* p,size_t n,VideoBytes& out) {
    if(NormalizeAnnexB(p,n,out)&&ParameterSets(codec,out))return true;
    out.clear();
    if(!IsHevc(codec)||!p||n<23||p[0]!=1||(p[21]&3)!=3)return false;
    size_t i=23;unsigned arrays=p[22];
    for(unsigned a=0;a<arrays;++a){
        if(n-i<3)return false;
        auto type=p[i++]&63;unsigned count=(unsigned(p[i])<<8)|p[i+1];i+=2;
        if(count>64)return false;
        for(unsigned j=0;j<count;++j){
            if(n-i<2)return false;
            size_t size=(size_t(p[i])<<8)|p[i+1];i+=2;
            if(!size||size>n-i||NalType(codec,p+i,size)!=type)return false;
            if(type>=32&&type<=34&&!AppendNal(out,p+i,size))return false;
            i+=size;
        }
    }
    return i==n&&ParameterSets(codec,out);
}
}
