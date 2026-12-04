#pragma once
#include <stdint.h>
#include <stddef.h>
#include "../../NRemote.Media/Timing/MediaTimingTypes.h"

#ifdef __cplusplus
extern "C" {
#endif
#define NR_MAC_API __attribute__((visibility("default")))

typedef struct NrMacDisplay {
    uint32_t id, width, height, refresh_millihz, dpi, primary;
    int32_t x, y;
    double logical_x, logical_y, logical_width, logical_height;
    char name[256];
} NrMacDisplay;
typedef struct NrMacMode { uint32_t width,height,refresh_millihz; } NrMacMode;
typedef struct NrMacModeState {
    uint32_t id;
    int32_t mode_id;
    uint32_t width,height,logical_width,logical_height,refresh_millihz;
    char uuid[40];
} NrMacModeState;
NR_MAC_API int32_t nr_mac_display_mode_state(uint32_t id,NrMacModeState* state);
NR_MAC_API int32_t nr_mac_display_mode_plan(uint32_t id,uint32_t width,uint32_t height,uint32_t refresh_millihz,uint32_t dpi_percent,NrMacModeState* before,NrMacModeState* target);
NR_MAC_API int32_t nr_mac_display_scale_modes(uint32_t id,NrMacModeState* items,uint32_t capacity,uint32_t* count);
NR_MAC_API int32_t nr_mac_display_mode_configure(const NrMacModeState* before,const NrMacModeState* target,uint32_t validate_only);
typedef struct NrMacInputEvent {
    uint32_t kind;
    int32_t x,y;
    uint32_t code,down,extended;
    int32_t wheel;
} NrMacInputEvent;
typedef struct NrMacInput NrMacInput;
NR_MAC_API int32_t nr_mac_displays(NrMacDisplay* items,uint32_t capacity,uint32_t* count);
NR_MAC_API int32_t nr_mac_modes(uint32_t id,NrMacMode* items,uint32_t capacity,uint32_t* count);
NR_MAC_API uint32_t nr_mac_permissions(void);
NR_MAC_API void nr_mac_request_permission(uint32_t permission);
NR_MAC_API int32_t nr_mac_identity_load(uint8_t* data,uint32_t capacity,uint32_t* count,uint32_t interactive);
NR_MAC_API int32_t nr_mac_identity_create(const uint8_t* data,uint32_t count,uint32_t interactive);
NR_MAC_API int32_t nr_mac_input_open(const NrMacDisplay* display,NrMacInput** result);
NR_MAC_API int32_t nr_mac_input_send(NrMacInput* input,const NrMacInputEvent* events,uint32_t count);
NR_MAC_API void nr_mac_input_close(NrMacInput* input);

// UI callbacks are delivered on AppKit's main thread. Text is borrowed only
// for the duration of the callback. IDs and strings never confer permission.
typedef void (*NrMacUiCallback)(int32_t kind,const char* text,int64_t a,int64_t b);
NR_MAC_API int32_t nr_mac_ui_run(NrMacUiCallback callback,uint32_t deferred_identity);
NR_MAC_API void nr_mac_ui_startup(int32_t state,const char* message);
NR_MAC_API void nr_mac_ui_status(const char* text);
NR_MAC_API void nr_mac_ui_host(int32_t running,const char* state);
NR_MAC_API void nr_mac_ui_devices(const char* json);
NR_MAC_API void nr_mac_ui_trusted(const char* json);
NR_MAC_API void nr_mac_ui_engine(const char* json);
NR_MAC_API void nr_mac_ui_connecting(int32_t active);
NR_MAC_API void nr_mac_ui_viewer(int32_t active);
NR_MAC_API void nr_mac_ui_local(const char* name,const char* addresses);
NR_MAC_API void nr_mac_ui_peer(const char* json);
NR_MAC_API void nr_mac_ui_approve(int64_t id,const char* title,const char* message,const char* allow,int32_t persistent);
NR_MAC_API void nr_mac_ui_edit_access(int64_t id,const char* name,const char* options);
NR_MAC_API void nr_mac_ui_cancel_approval(int64_t id);
NR_MAC_API void nr_mac_ui_file_state(int32_t role,int32_t phase,int32_t active,double percent,
    const char* name,const char* message,const char* amount);
NR_MAC_API void nr_mac_ui_file_pick(int64_t id,int32_t role,int32_t save,const char* title,const char* message,const char* suggested);
NR_MAC_API void nr_mac_ui_file_cancel_pick(int64_t id);
NR_MAC_API void nr_mac_ui_quit(void);

// Media window is retained by the UI until the controller closes its session.
typedef struct NrMacVideoView NrMacVideoView;
typedef struct NrMacViewport NrMacViewport;
// A pointer event carries the exact displayed raster. The borrowed snapshot
// is valid only for this callback; NULL means there is no current picture.
typedef void (*NrMacVideoCallback)(int32_t kind,int32_t x,int32_t y,uint32_t code,int32_t value,const NrMacViewport* raster);
NR_MAC_API NrMacVideoView* nr_mac_ui_video_open(const char* title,NrMacVideoCallback callback);
NR_MAC_API void nr_mac_ui_video_close(NrMacVideoView* view);
NR_MAC_API void nr_mac_ui_video_status(NrMacVideoView* view,const char* text);
NR_MAC_API void nr_mac_ui_video_input(NrMacVideoView* view,uint32_t enabled);
NR_MAC_API void nr_mac_ui_video_cursor(NrMacVideoView* view,uint32_t enabled,uint32_t visible,uint32_t on_display,
    int32_t x,int32_t y,uint64_t shape,uint32_t width,uint32_t height,uint32_t hotspot_x,uint32_t hotspot_y,
    const uint8_t* rgba,uint32_t length);
NR_MAC_API void nr_mac_ui_video_clipboard(NrMacVideoView* view,uint32_t enabled);
NR_MAC_API void nr_mac_ui_video_system_scale(NrMacVideoView* view,const char* json);
NR_MAC_API void nr_mac_ui_video_audio(NrMacVideoView* view,uint32_t enabled,uint32_t muted);
NR_MAC_API int32_t nr_mac_clipboard_read(uint8_t* data,uint32_t capacity,uint32_t* count);
NR_MAC_API int32_t nr_mac_clipboard_write(const uint8_t* data,uint32_t count);
NR_MAC_API int32_t nr_mac_ui_video_size(NrMacVideoView* view,uint32_t* width,uint32_t* height);
NR_MAC_API int32_t nr_mac_ui_video_display(NrMacVideoView* view,NrMacDisplay* display);
NR_MAC_API uint32_t nr_mac_display_hdr(uint32_t display);
NR_MAC_API int32_t nr_mac_ui_video_colour(NrMacVideoView* view,uint32_t hdr);
typedef struct NrMacMedia NrMacMedia;
typedef struct NrMacMediaInfo { uint32_t width,height,fps,bitrate,audio,codec; } NrMacMediaInfo;
typedef struct NrMacAudioStats { uint32_t state,muted; int32_t error; uint32_t reserved; uint64_t packets,concealed,dropped; } NrMacAudioStats;
typedef struct NrMacMediaStats { uint32_t state; int32_t error; uint64_t frames,bytes,dropped,processed; } NrMacMediaStats;
struct NrMacViewport {
    uint32_t width,height,frame_width,frame_height;
    int32_t source_left,source_top,source_right,source_bottom;
    int32_t dest_left,dest_top,dest_right,dest_bottom;
};
NR_MAC_API int32_t nr_mac_media_host(uint32_t display,const char* local,const char* remote,
    const NrMacMediaInfo* info,NrMacMedia** result);
NR_MAC_API int32_t nr_mac_media_view(NrMacVideoView* view,const char* local,const char* remote,
    const NrMacMediaInfo* info,NrMacMedia** result);
NR_MAC_API int32_t nr_mac_media_local(NrMacMedia* media,char* output,uint32_t capacity,uint32_t* written);
NR_MAC_API int32_t nr_mac_media_remote(NrMacMedia* media,const char* sdp,uint32_t length);
NR_MAC_API int32_t nr_mac_media_stats(NrMacMedia* media,NrMacMediaStats* stats);
NR_MAC_API int32_t nr_mac_media_timing(NrMacMedia* media,NrMediaTiming* timing);
NR_MAC_API int32_t nr_mac_media_viewport(NrMacMedia* media,const NrMacViewport* viewport);
NR_MAC_API uint32_t nr_mac_media_codec(uint32_t encode,uint32_t codec,uint32_t width,uint32_t height,uint32_t display);
NR_MAC_API int32_t nr_mac_media_audio_probe(uint32_t capture);
NR_MAC_API int32_t nr_mac_media_audio_stats(NrMacMedia* media,NrMacAudioStats* stats);
NR_MAC_API int32_t nr_mac_media_audio_mute(NrMacMedia* media,uint32_t muted);
NR_MAC_API void nr_mac_media_close(NrMacMedia* media);
#ifdef __cplusplus
}
#endif
