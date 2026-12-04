#pragma once
#include <cstdint>
#include <vector>
#include <chrono>
#include <cstddef>

namespace nr {
enum class VideoCodec : uint32_t { H264Main=0, HevcMain=1, Hevc444=2, HevcHdr10=3 };
inline constexpr bool IsHevc(VideoCodec codec) noexcept { return codec==VideoCodec::HevcMain||codec==VideoCodec::Hevc444||codec==VideoCodec::HevcHdr10; }
inline constexpr bool Is444(VideoCodec codec) noexcept { return codec==VideoCodec::Hevc444; }
inline constexpr bool IsHdr(VideoCodec codec) noexcept { return codec==VideoCodec::HevcHdr10; }
using VideoBytes=std::vector<std::byte>;
struct EncodedAccessUnit {
    VideoBytes annex_b;
    int64_t pts_100ns = 0;
    bool keyframe = false;
    std::chrono::steady_clock::time_point received_at{}; // Local receive callback, not RTP time.
};

struct EncoderSettings {
    uint32_t width, height, fps, bitrate;
    VideoCodec codec=VideoCodec::H264Main;
};
}
