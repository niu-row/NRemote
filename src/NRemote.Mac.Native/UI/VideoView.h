#pragma once
#import <AppKit/AppKit.h>
#import <QuartzCore/CAMetalLayer.h>
#import <Metal/Metal.h>
#include "../Interop/nremote_mac.h"
#include <atomic>
#include <mutex>
#include <memory>
#include <cstring>

// Shared by the AppKit input thread and the Metal presentation callbacks.
// No pointer event may use an unpresented or invalidated raster.
struct NrMacPresentation {
    std::mutex mutex;
    NrMacViewport requested{},displayed{};
    uint64_t revision=1;
    void Invalidate(){
        std::lock_guard lock(mutex);++revision;requested={};displayed={};
    }
    void Request(const NrMacViewport& raster){
        std::lock_guard lock(mutex);
        if(std::memcmp(&requested,&raster,sizeof(raster))!=0){
            ++revision;requested=raster;displayed={};
        }
    }
    bool Requested(NrMacViewport& raster,uint64_t& version){
        std::lock_guard lock(mutex);raster=requested;version=revision;return raster.width&&raster.height;
    }
    bool Displayed(NrMacViewport& raster){
        std::lock_guard lock(mutex);raster=displayed;return raster.width&&raster.height;
    }
    void Presented(const NrMacViewport& raster,uint64_t version){
        std::lock_guard lock(mutex);if(version==revision)displayed=raster;
    }
};

struct NrMacVideoView {
    __strong NSWindow* window;
    __strong NSView* surface;
    __strong CAMetalLayer* layer;
    __strong NSTextField* status;
    __strong id delegate;
    NrMacVideoCallback callback=nullptr;
    std::shared_ptr<NrMacPresentation> presentation=std::make_shared<NrMacPresentation>();
    std::atomic<uint32_t> width{0},height{0};
    std::atomic<bool> input{false},visible{true},hdrAvailable{false};
};

// AppKit main-thread construction without ordering or activating the window.
// nr_mac_ui_video_open presents the returned view; close owns its destruction.
NrMacVideoView* nr_create_video_view(const char* title,NrMacVideoCallback callback);
