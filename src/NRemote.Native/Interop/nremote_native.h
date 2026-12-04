#pragma once
#include <stdint.h>
#include <stddef.h>
#include "../../NRemote.Media/Timing/MediaTimingTypes.h"

#ifdef NR_EXPORTS
#define NR_API extern "C" __declspec(dllexport)
#else
#define NR_API extern "C" __declspec(dllimport)
#endif

struct NrMode {
    uint32_t width;
    uint32_t height;
    uint32_t refresh_millihz;
};
struct NrDisplay {
    wchar_t id[32];
    wchar_t name[128];
    int32_t x;
    int32_t y;
    NrMode current;
    uint32_t dpi_x;
    uint32_t dpi_y;
    uint32_t primary;
    uint32_t mode_count;
};
struct NrDisplaySnapshot;
NR_API int32_t nr_display_snapshot_open(NrDisplaySnapshot** snapshot);
NR_API void nr_display_snapshot_close(NrDisplaySnapshot* snapshot);
NR_API uint32_t nr_display_count(const NrDisplaySnapshot* snapshot);
NR_API int32_t nr_display_get(const NrDisplaySnapshot* snapshot, uint32_t index, NrDisplay* info);
NR_API int32_t nr_display_mode_get(const NrDisplaySnapshot* snapshot, uint32_t display, uint32_t index, NrMode* mode);

struct NrCapture;
struct NrFrame {
    uint32_t width;
    uint32_t height;
    uint32_t rotation;
    uint32_t accumulated_frames;
    int64_t present_qpc;
};
// Thread-affine capture, called from the native video worker. S_FALSE means no new frame.
// Texture/device are COM references, released by the consumer. The texture is updated by next().
NR_API int32_t nr_capture_open(const wchar_t* display_id, NrCapture** capture);
NR_API int32_t nr_capture_open_profile(const wchar_t* display_id,uint32_t codec,NrCapture** capture);
NR_API int32_t nr_capture_open_profile_ex(const wchar_t* display_id,uint32_t codec,uint32_t cursorless,NrCapture** capture);
NR_API uint32_t nr_capture_cursorless(const NrCapture* capture);
// Borrowed wait handle; only the owning capture worker may wait on it.
void* nr_capture_wake_handle(const NrCapture* capture);
NR_API int32_t nr_capture_next(NrCapture* capture, uint32_t timeout_ms, NrFrame* info);
NR_API int32_t nr_capture_get_texture(NrCapture* capture, void** device, void** texture);
NR_API void nr_capture_close(NrCapture* capture);

struct NrCodecProbe {
    uint32_t h264_hardware_encoders;
    uint32_t h264_hardware_decoders;
    uint32_t hevc_hardware_encoders;
    uint32_t hevc_hardware_decoders;
    uint32_t h264_software_encoders;
    uint32_t h264_software_decoders;
    uint32_t hevc_software_encoders;
    uint32_t hevc_software_decoders;
};
// Registered transforms only; a real codec session must still negotiate resolution/profile/fps.
NR_API int32_t nr_codec_probe(NrCodecProbe* probe);

NR_API int32_t nr_display_id_for_window(void* hwnd, wchar_t* id, uint32_t capacity);

struct NrVideoCodecProbe {
    uint32_t stage;
    int32_t error;
    uint32_t frames_in;
    uint32_t frames_out;
    uint32_t bytes;
    uint32_t keyframes;
    uint32_t decoded_frames;
    uint32_t rendered_frames;
    wchar_t adapter[128];
    wchar_t encoder[128];
    wchar_t decoder[128];
};
// Uses generated GPU test textures, never desktop pixels.
NR_API int32_t nr_video_codec_probe(uint32_t width,uint32_t height,uint32_t fps,uint32_t bitrate,
    uint32_t codec,uint32_t loopback,NrVideoCodecProbe* result);
NR_API uint32_t nr_video_encode(const wchar_t* display,uint32_t width,uint32_t height,uint32_t codec);
NR_API uint32_t nr_video_decode(uint32_t width,uint32_t height,uint32_t codec,void* window);

struct NrDesktopEncodeProbe {
    uint32_t stage;
    int32_t error;
    uint32_t width, height, frames_in, frames_out, keyframes;
    uint32_t cursorless, direct_capture;
    wchar_t adapter[128];
    wchar_t encoder[128];
};
NR_API int32_t nr_desktop_encode_probe(const wchar_t* display_id, uint32_t fps, uint32_t bitrate,uint32_t cursorless,NrDesktopEncodeProbe* result);

struct NrMedia;
struct NrMediaInfo { uint32_t width, height, fps, bitrate, audio, codec, cursorless; };
struct NrAudioStats { uint32_t state,muted; int32_t error; uint32_t reserved; uint64_t packets,concealed,dropped; };
struct NrMediaStats { uint32_t state; int32_t error; uint64_t frames, bytes, dropped, processed; uint32_t failure_stage; int32_t last_error; };
struct NrViewport {
    uint32_t width,height,frame_width,frame_height;
    int32_t source_left,source_top,source_right,source_bottom;
    int32_t dest_left,dest_top,dest_right,dest_bottom;
};
NR_API int32_t nr_media_host_open(const wchar_t* display_id,const char* local,const char* remote,
    uint32_t fps,uint32_t bitrate,uint32_t audio,uint32_t codec,uint32_t cursorless,NrMedia** media,NrMediaInfo* info);
NR_API int32_t nr_media_view_open(void* hwnd,const char* local,const char* remote,const NrMediaInfo* info,NrMedia** media);
NR_API int32_t nr_media_local_description(NrMedia* media,char* output,uint32_t capacity,uint32_t* written);
NR_API int32_t nr_media_remote_description(NrMedia* media,const char* sdp,uint32_t length);
NR_API int32_t nr_media_stats(NrMedia* media,NrMediaStats* stats);
NR_API int32_t nr_media_timing(NrMedia* media,NrMediaTiming* timing);
NR_API int32_t nr_media_viewport(NrMedia* media,const NrViewport* viewport);
NR_API int32_t nr_media_audio_probe(uint32_t capture);
NR_API int32_t nr_media_audio_stats(NrMedia* media,NrAudioStats* stats);
NR_API int32_t nr_media_audio_mute(NrMedia* media,uint32_t muted);
NR_API void nr_media_close(NrMedia* media);

struct NrInputLease;
struct NrInputEvent { uint32_t kind; int32_t x,y; uint32_t code,down,extended; int32_t wheel; };
NR_API int32_t nr_input_open(const wchar_t* display,int32_t x,int32_t y,uint32_t width,uint32_t height,NrInputLease** lease);
NR_API int32_t nr_input_send(NrInputLease* lease,const NrInputEvent* events,uint32_t count);
struct NrCursorState {
    uint64_t shape;
    uint32_t visible,on_display;
    int32_t x,y;
    uint32_t width,height,hotspot_x,hotspot_y,written;
};
NR_API int32_t nr_input_cursor(NrInputLease* lease,uint64_t known_shape,NrCursorState* state,uint8_t* rgba,uint32_t capacity);
NR_API void nr_input_close(NrInputLease* lease);

struct NrRtcProbe {
    uint32_t stage;
    int32_t error;
    uint32_t encoded,received,decoded,rendered,foreign_candidate_rejected;
    uint64_t bytes;
    wchar_t adapter[128];
    char detail[256];
};
NR_API int32_t nr_rtc_video_probe(const char* address,uint32_t width,uint32_t height,NrRtcProbe* result);

struct NrTopology;
struct NrDisplayState {
    wchar_t adapter[128],monitor[128],source[32],name[128];
    uint32_t target_id,active,managed_virtual,mutable_mode;
    int32_t x,y;
    NrMode mode;
    uint32_t rotation,dpi_supported,dpi_percent,dpi_min,dpi_max;
};
// Stable adapter and monitor device paths bind changes to the intended target.
NR_API int32_t nr_topology_open(NrTopology** snapshot);
NR_API void nr_topology_close(NrTopology* snapshot);
NR_API uint32_t nr_topology_count(const NrTopology* snapshot);
NR_API int32_t nr_topology_get(const NrTopology* snapshot,uint32_t index,NrDisplayState* state);
// apply=0 is a read-only CCD validation. No persistence or driver installation.
NR_API int32_t nr_display_configure(const NrDisplayState* expected,const NrMode* mode,
    int32_t x,int32_t y,uint32_t enabled,uint32_t apply);
NR_API int32_t nr_display_workspace(const NrDisplayState* expected,const NrMode* mode,
    const NrDisplayState* before,const NrDisplayState* after,uint32_t count,uint32_t enable,uint32_t apply);
NR_API int32_t nr_display_set_dpi(const NrDisplayState* expected,uint32_t percent);
