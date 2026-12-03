#pragma once
#include "VideoBitstream.h"
#include <array>
#include <stdexcept>

namespace nr {
// A small bounded SPS reader. This verifies the coded sample format, not
// a driver's requested settings. It deliberately stops at VUI colour fields.
struct HevcFormat {
    uint32_t profile=0,chroma=0,depth=0,width=0,height=0;
    uint32_t primaries=2,transfer=2,matrix=2;
    bool full_range=false,colour_present=false,range_present=false;
};
namespace detail {
class SpsReader {
public:
    explicit SpsReader(const uint8_t* data,size_t n) {
        if(!data||n<3||n>65536)throw std::invalid_argument("Invalid SPS size");
        unsigned zeros=0;
        for(size_t i=2;i<n;++i){
            uint8_t b=data[i];
            if(zeros>=2&&b==3){
                if(i+1>=n||data[i+1]>3)throw std::invalid_argument("Invalid RBSP escape");
                zeros=0;continue;
            }
            bytes_.push_back(b);zeros=b==0?zeros+1:0;
        }
    }
    uint32_t Bits(unsigned n){
        if(n>32||pos_+n>bytes_.size()*8)throw std::invalid_argument("Truncated SPS");
        uint32_t value=0;
        while(n--){value=(value<<1)|((bytes_[pos_/8]>>(7-pos_%8))&1);++pos_;}
        return value;
    }
    void Skip(unsigned n){while(n>32){Bits(32);n-=32;}Bits(n);}
    uint32_t Ue(uint32_t max=0x7fffffffu){
        unsigned z=0;
        while(!Bits(1))if(++z>30)throw std::invalid_argument("SPS Golomb overflow");
        uint32_t v=((1u<<z)-1)+Bits(z);
        if(v>max)throw std::invalid_argument("SPS field out of range");
        return v;
    }
    void Se(){Ue();}
private:
    std::vector<uint8_t> bytes_;
    size_t pos_=0;
};
inline HevcFormat ReadSps(const uint8_t* data,size_t n){
    SpsReader r(data,n);HevcFormat f;
    r.Skip(4);unsigned sub=r.Bits(3);if(sub>6)throw std::invalid_argument("Invalid sublayer count");
    r.Skip(1);
    r.Skip(3);f.profile=r.Bits(5);r.Skip(32+48+8);
    std::array<bool,7> profile{},level{};
    for(unsigned i=0;i<sub;++i){profile[i]=r.Bits(1)!=0;level[i]=r.Bits(1)!=0;}
    if(sub)r.Skip((8-sub)*2);
    for(unsigned i=0;i<sub;++i){if(profile[i])r.Skip(88);if(level[i])r.Skip(8);}
    r.Ue(15);f.chroma=r.Ue(3);
    if(f.chroma==3&&r.Bits(1))throw std::invalid_argument("Separate colour planes unsupported");
    f.width=r.Ue(8192+128);f.height=r.Ue(8192+128);
    if(r.Bits(1)){
        uint32_t l=r.Ue(8192),rr=r.Ue(8192),t=r.Ue(8192),b=r.Ue(8192);
        uint32_t sx=(f.chroma==1||f.chroma==2)?2:1,sy=f.chroma==1?2:1;
        if((l+rr)*sx>=f.width||(t+b)*sy>=f.height)throw std::invalid_argument("Invalid conformance window");
        f.width-=(l+rr)*sx;f.height-=(t+b)*sy;
    }
    f.depth=r.Ue(8)+8;
    if(r.Ue(8)+8!=f.depth)throw std::invalid_argument("Mismatched component bit depth");
    unsigned poc_bits=r.Ue(12)+4;
    bool ordering=r.Bits(1)!=0;
    for(unsigned i=ordering?0:sub;i<=sub;++i){r.Ue(16);r.Ue(16);r.Ue();}
    for(int i=0;i<6;++i)r.Ue(16);
    if(r.Bits(1)&&r.Bits(1)){
        for(unsigned size=0;size<4;++size)for(unsigned matrix=0;matrix<6;matrix+=(size==3?3:1)){
            if(!r.Bits(1)){r.Ue(5);continue;}
            unsigned count=std::min(64u,1u<<(4+2*size));
            if(size>1)r.Se();
            for(unsigned j=0;j<count;++j)r.Se();
        }
    }
    r.Skip(2);
    if(r.Bits(1)){r.Skip(8);r.Ue(8);r.Ue(8);r.Skip(1);}
    unsigned refs=r.Ue(64);
    std::array<unsigned,64> counts{};
    for(unsigned i=0;i<refs;++i){
        if(i&&r.Bits(1)){
            r.Skip(1);r.Ue();
            unsigned count=0;
            for(unsigned j=0;j<=counts[i-1];++j){bool used=r.Bits(1)!=0;if(used||r.Bits(1))++count;}
            if(count>64)throw std::invalid_argument("Too many reference pictures");
            counts[i]=count;
        }else{
            auto neg=r.Ue(64),pos=r.Ue(64);
            if(neg+pos>64)throw std::invalid_argument("Too many reference pictures");
            counts[i]=neg+pos;
            for(unsigned j=0;j<counts[i];++j){r.Ue();r.Skip(1);}
        }
    }
    if(r.Bits(1)){unsigned count=r.Ue(32);for(unsigned j=0;j<count;++j)r.Skip(poc_bits+1);}
    r.Skip(2);
    if(r.Bits(1)){
        if(r.Bits(1)&&r.Bits(8)==255)r.Skip(32);
        if(r.Bits(1))r.Skip(1);
        if(r.Bits(1)){
            r.Skip(3);f.full_range=r.Bits(1)!=0;f.range_present=true;
            if(r.Bits(1)){f.primaries=r.Bits(8);f.transfer=r.Bits(8);f.matrix=r.Bits(8);f.colour_present=true;}
        }
    }
    return f;
}
}
inline bool HevcSpsMatches(const EncoderSettings& settings,const std::vector<uint8_t>& packet,bool require_sps=false) noexcept {
    if(!IsHevc(settings.codec))return true;
    bool seen=false,valid=true;
    try{
        VisitNals(packet,[&](const uint8_t* p,size_t n){
            if(NalType(settings.codec,p,n)!=33)return;
            seen=true;
            auto f=detail::ReadSps(p,n);
            const bool hdr=IsHdr(settings.codec),full=Is444(settings.codec);
            const unsigned profile=full?4u:hdr?2u:1u;
            if(f.profile!=profile||f.chroma!=(full?3u:1u)||f.depth!=((full||hdr)?10u:8u)||
                f.width!=settings.width||f.height!=settings.height||f.full_range)valid=false;
            if(hdr){
                if(!f.colour_present||!f.range_present||f.primaries!=9||f.transfer!=16||f.matrix!=9)valid=false;
            }else if(full&&f.colour_present){
                // The SDR 4:4:4 profile is BT.709; unspecified colour fields
                // are allowed, explicitly conflicting signalling is not.
                if((f.primaries!=1&&f.primaries!=2)||(f.transfer!=1&&f.transfer!=2)||(f.matrix!=1&&f.matrix!=2))valid=false;
            }
        });
    }catch(...){return false;}
    return valid&&(!require_sps||seen);
}
}
