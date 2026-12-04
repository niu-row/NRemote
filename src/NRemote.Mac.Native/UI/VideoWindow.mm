#include "VideoView.h"
#include "UiCommon.h"
#include "../Platform/Display.h"
#include "../Input/KeyMap.h"
#include "../Input/WheelInput.h"
#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <memory>
#include <IOKit/hidsystem/IOLLEvent.h>

using namespace nr::ui;
namespace {
__weak CAMetalLayer* activeVideoLayer;
}
void nr::ui::SetLowLatencyPresentation(bool enabled){
    activeVideoLayer.displaySyncEnabled=!enabled;
}

// This visual indicator never intercepts pointer events.
@interface NRRemotePointer : NSImageView
@end
@implementation NRRemotePointer
-(NSView*)hitTest:(NSPoint)point{return nil;}
@end

@interface NRSurface : NSView
@property(nonatomic) NrMacVideoView* owner;
@property(nonatomic) BOOL pan;
-(void)refreshPointer;
-(void)cursorState:(BOOL)enabled visible:(BOOL)visible onDisplay:(BOOL)onDisplay x:(int32_t)x y:(int32_t)y
    shape:(uint64_t)shape width:(uint32_t)width height:(uint32_t)height hotspotX:(uint32_t)hx hotspotY:(uint32_t)hy
    rgba:(const uint8_t*)rgba length:(uint32_t)length;
@end
@implementation NRSurface {
    std::array<bool,128> _modifiers;
    nr::mac::WheelInput _wheel;
    NSPoint _last;
    BOOL _dragging;
    BOOL _separatePointer,_remoteVisible,_remoteOnDisplay;
    int32_t _remoteX,_remoteY;
    uint64_t _remoteShape;
    uint32_t _shapeWidth,_shapeHeight,_hotspotX,_hotspotY;
    NSBitmapImageRep* _pointerBitmap;
    NSCursor* _remoteCursor;
    NSCursor* _appliedCursor;
    NRRemotePointer* _pointerIndicator;
    NSSize _cursorSize;
}
-(BOOL)isFlipped{return YES;}
-(BOOL)acceptsFirstResponder{return YES;}
-(BOOL)acceptsFirstMouse:(NSEvent*)event{return YES;}
-(void)updateTrackingAreas{
    [super updateTrackingAreas];
    for(NSTrackingArea* a in self.trackingAreas)[self removeTrackingArea:a];
    [self addTrackingArea:[[NSTrackingArea alloc]initWithRect:NSZeroRect
        options:NSTrackingMouseMoved|NSTrackingMouseEnteredAndExited|NSTrackingCursorUpdate|NSTrackingActiveInKeyWindow|NSTrackingInVisibleRect owner:self userInfo:nil]];
}
-(void)layout{[super layout];[self updatePixels];}
-(void)viewDidMoveToWindow{[super viewDidMoveToWindow];[self updatePixels];}
-(void)viewDidChangeBackingProperties{[super viewDidChangeBackingProperties];[self updatePixels];}
-(void)updatePixels{
    if(!_owner)return;
    NSRect px=[self convertRectToBacking:self.bounds];
    uint32_t w=uint32_t(std::max(0.0,std::round(px.size.width))),h=uint32_t(std::max(0.0,std::round(px.size.height)));
    const bool changed=_owner->width!=w||_owner->height!=h;
    if(changed){_owner->presentation->Invalidate();[self releaseInput];}
    _owner->layer.frame=self.bounds;_owner->layer.contentsScale=self.window.backingScaleFactor?:1;
    if(w&&h)_owner->layer.drawableSize=CGSizeMake(w,h);
    _owner->width=w;_owner->height=h;
    if(changed)_owner->callback(7,0,0,0,0,nullptr);
}
-(NSPoint)pixel:(NSEvent*)e{
    NSPoint p=[self convertPoint:e.locationInWindow fromView:nil];NSRect b=self.bounds;
    if(!_owner||b.size.width<=0||b.size.height<=0)return NSMakePoint(-1,-1);
    // Map from the actual surface bounds to its drawable's physical pixels.
    // In particular, neither the window origin nor a Retina backing origin
    // is an offset within the rendered texture.
    return NSMakePoint((p.x-NSMinX(b))*double(_owner->width.load())/NSWidth(b),
                       (p.y-NSMinY(b))*double(_owner->height.load())/NSHeight(b));
}
-(void)restoreLocalCursor{
    if(_appliedCursor){
        _appliedCursor=nil;
        // Do not set a global cursor while another application is active.
        if(NSApp.active&&self.window.keyWindow)[NSCursor.arrowCursor set];
    }
}
-(void)refreshPointer{
    if(!_owner||!_separatePointer){
        [self restoreLocalCursor];_pointerIndicator.hidden=YES;return;
    }
    NrMacViewport r{};
    if(!_owner->presentation->Displayed(r)||r.width!=_owner->width||r.height!=_owner->height||
        r.source_right<=r.source_left||r.source_bottom<=r.source_top||r.dest_right<=r.dest_left||r.dest_bottom<=r.dest_top){
        [self restoreLocalCursor];_pointerIndicator.hidden=YES;return;
    }
    const NSRect bounds=self.bounds;
    if(!r.width||!r.height||NSWidth(bounds)<=0||NSHeight(bounds)<=0)return;
    const double px=NSWidth(bounds)/r.width,py=NSHeight(bounds)/r.height;
    const double sx=px*(r.dest_right-r.dest_left)/double(r.source_right-r.source_left);
    const double sy=py*(r.dest_bottom-r.dest_top)/double(r.source_bottom-r.source_top);
    NSCursor* cursor=NSCursor.arrowCursor;
    NSPoint hotspot=cursor.hotSpot;
    if(_pointerBitmap&&_remoteShape){
        NSSize size=NSMakeSize(std::clamp(_shapeWidth*sx,1.0,128.0),std::clamp(_shapeHeight*sy,1.0,128.0));
        if(!_remoteCursor||!NSEqualSizes(_cursorSize,size)){
            NSImage* image=[[NSImage alloc]initWithSize:size];
            _pointerBitmap.size=size;[image addRepresentation:_pointerBitmap];
            _remoteCursor=[[NSCursor alloc]initWithImage:image hotSpot:NSMakePoint(_hotspotX*size.width/_shapeWidth,_hotspotY*size.height/_shapeHeight)];
            _cursorSize=size;
        }
        cursor=_remoteCursor;hotspot=cursor.hotSpot;
    }
    NSPoint local=[self convertPoint:self.window.mouseLocationOutsideOfEventStream fromView:nil];
    NSPoint inContent=[self.window.contentView.superview convertPoint:self.window.mouseLocationOutsideOfEventStream fromView:nil];
    NSView* hit=[self.window.contentView hitTest:inContent];
    bool over=NSApp.active&&self.window.keyWindow&&_owner->input&&!_pan&&hit==self&&
        NSPointInRect(local,NSMakeRect(NSMinX(bounds)+r.dest_left*px,NSMinY(bounds)+r.dest_top*py,
                                      (r.dest_right-r.dest_left)*px,(r.dest_bottom-r.dest_top)*py));
    if(over){
        if(!_remoteVisible&&_remoteOnDisplay){
            static NSCursor* blank;
            if(!blank)blank=[[NSCursor alloc]initWithImage:[[NSImage alloc]initWithSize:NSMakeSize(1,1)] hotSpot:NSZeroPoint];
            cursor=blank;
        }
        // AppKit's hardware cursor is the prediction: it moves immediately,
        // at the exact local event hotspot, with the remote Windows shape.
        [cursor set];_appliedCursor=cursor;_pointerIndicator.hidden=YES;return;
    }
    [self restoreLocalCursor];
    bool show=_remoteVisible&&_remoteOnDisplay&&_remoteX>=r.source_left&&_remoteX<r.source_right&&
        _remoteY>=r.source_top&&_remoteY<r.source_bottom;
    if(!show){_pointerIndicator.hidden=YES;return;}
    if(!_pointerIndicator){
        _pointerIndicator=[[NRRemotePointer alloc]initWithFrame:NSZeroRect];
        _pointerIndicator.imageScaling=NSImageScaleAxesIndependently;
        [self addSubview:_pointerIndicator positioned:NSWindowAbove relativeTo:nil];
    }
    NSImage* image=cursor.image;
    _pointerIndicator.image=image;
    _pointerIndicator.frame=NSMakeRect(NSMinX(bounds)+r.dest_left*px+(_remoteX-r.source_left)*sx-hotspot.x,
        NSMinY(bounds)+r.dest_top*py+(_remoteY-r.source_top)*sy-hotspot.y,image.size.width,image.size.height);
    _pointerIndicator.hidden=NO;
}
-(void)cursorState:(BOOL)enabled visible:(BOOL)visible onDisplay:(BOOL)onDisplay x:(int32_t)x y:(int32_t)y
    shape:(uint64_t)shape width:(uint32_t)width height:(uint32_t)height hotspotX:(uint32_t)hx hotspotY:(uint32_t)hy
    rgba:(const uint8_t*)rgba length:(uint32_t)length{
    _separatePointer=enabled;_remoteVisible=visible;_remoteOnDisplay=onDisplay;_remoteX=x;_remoteY=y;
    if(!enabled||!shape){
        _remoteShape=0;_pointerBitmap=nil;_remoteCursor=nil;
    }else if(shape!=_remoteShape&&rgba&&width&&height&&width<=128&&height<=128&&hx<width&&hy<height&&length==width*height*4){
        auto bitmap=[[NSBitmapImageRep alloc]initWithBitmapDataPlanes:nullptr pixelsWide:width pixelsHigh:height
            bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSCalibratedRGBColorSpace
            bitmapFormat:NSBitmapFormatAlphaNonpremultiplied bytesPerRow:width*4 bitsPerPixel:32];
        if(bitmap&&bitmap.bitmapData){
            memcpy(bitmap.bitmapData,rgba,length);
            _pointerBitmap=bitmap;_remoteCursor=nil;_remoteShape=shape;_shapeWidth=width;_shapeHeight=height;_hotspotX=hx;_hotspotY=hy;
        }
    }
    [self refreshPointer];
}
-(void)mouseEntered:(NSEvent*)e{[self refreshPointer];}
-(void)mouseExited:(NSEvent*)e{_wheel.Reset();[self restoreLocalCursor];[self refreshPointer];}
-(void)cursorUpdate:(NSEvent*)e{if(_separatePointer)[self refreshPointer];else [super cursorUpdate:e];}
-(void)emit:(int)kind event:(NSEvent*)e code:(uint32_t)code value:(int32_t)value{
    if(!_owner)return;
    auto p=[self pixel:e];
    const int32_t x=int32_t(std::floor(p.x)),y=int32_t(std::floor(p.y));
    NrMacViewport raster{};
    const bool valid=_owner->presentation->Displayed(raster)&&raster.width==_owner->width&&raster.height==_owner->height;
    const bool inside=valid&&x>=raster.dest_left&&x<raster.dest_right&&y>=raster.dest_top&&y<raster.dest_bottom;
    // Separate cursor uses the current local hotspot, not the delayed video.
    if(!inside&&!(kind==2&&value==0))return;
    _owner->callback(kind,x,y,code,value,valid?&raster:nullptr);
}
-(BOOL)eventOverSurface:(NSEvent*)e{
    auto content=self.window.contentView;
    if(!content)return NO;
    auto p=[content.superview convertPoint:e.locationInWindow fromView:nil];
    return [content hitTest:p]==self;
}
-(void)mouseMoved:(NSEvent*)e{
    [self refreshPointer];
    if(_owner&&_owner->input&&!_pan&&[self eventOverSurface:e])[self emit:1 event:e code:0 value:0];
}
-(void)mouseDown:(NSEvent*)e{
    [self.window makeFirstResponder:self];
    if(_pan){_dragging=YES;_last=[self pixel:e];return;}
    if(_owner&&_owner->input)[self emit:2 event:e code:1 value:1];
}
-(void)mouseUp:(NSEvent*)e{
    if(_pan){_dragging=NO;return;}
    if(_owner&&_owner->input)[self emit:2 event:e code:1 value:0];
}
-(void)mouseDragged:(NSEvent*)e{
    if(_pan&&_dragging){auto p=[self pixel:e];_owner->presentation->Invalidate();_owner->callback(10,int32_t(p.x-_last.x),int32_t(p.y-_last.y),0,0,nullptr);_last=p;}
    else if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];
}
-(void)rightMouseDown:(NSEvent*)e{[self.window makeFirstResponder:self];if(_owner&&_owner->input&&!_pan)[self emit:2 event:e code:2 value:1];}
-(void)rightMouseUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:2 event:e code:2 value:0];}
-(void)rightMouseDragged:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];}
-(void)otherMouseDown:(NSEvent*)e{if(_owner&&_owner->input&&!_pan&&e.buttonNumber<5)[self emit:2 event:e code:uint32_t(e.buttonNumber+1) value:1];}
-(void)otherMouseUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan&&e.buttonNumber<5)[self emit:2 event:e code:uint32_t(e.buttonNumber+1) value:0];}
-(void)otherMouseDragged:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];}
-(void)scrollWheel:(NSEvent*)e{
    if(!_owner||!_owner->input||_pan||![self eventOverSurface:e]){
        _wheel.Reset();return;
    }
    // Do not retain scroll direction state in letterboxing or a raster that
    // has not been presented, including while a media generation changes.
    const auto p=[self pixel:e];
    NrMacViewport raster{};
    if(!_owner->presentation->Displayed(raster)||raster.width!=_owner->width||raster.height!=_owner->height||
        p.x<raster.dest_left||p.x>=raster.dest_right||p.y<raster.dest_top||p.y>=raster.dest_bottom){
        _wheel.Reset();return;
    }
    if(auto delta=_wheel.Consume(e))[self emit:3 event:e code:0 value:delta];
}
-(void)keyDown:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)if(auto code=nr::ToScan(e.keyCode))_owner->callback(4,0,0,*code,1,nullptr);}
-(void)keyUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)if(auto code=nr::ToScan(e.keyCode))_owner->callback(4,0,0,*code,0,nullptr);}
-(void)flagsChanged:(NSEvent*)e{
    if(!_owner||!_owner->input||_pan||e.keyCode>=_modifiers.size())return;
    auto code=nr::ToScan(e.keyCode);if(!code)return;
    if(e.keyCode==57){_owner->callback(4,0,0,*code,1,nullptr);_owner->callback(4,0,0,*code,0,nullptr);return;}
    // A focus change clears forwarded state, but does not physically release
    // the user's keyboard. Read the actual left/right modifier state rather
    // than treating the next flagsChanged event as an unconditional toggle.
    uint64_t side=0,group=0,aggregate=0;
    switch(e.keyCode){
        case 54:side=NX_DEVICERCMDKEYMASK;group=NX_DEVICELCMDKEYMASK|NX_DEVICERCMDKEYMASK;aggregate=NSEventModifierFlagCommand;break;
        case 55:side=NX_DEVICELCMDKEYMASK;group=NX_DEVICELCMDKEYMASK|NX_DEVICERCMDKEYMASK;aggregate=NSEventModifierFlagCommand;break;
        case 56:side=NX_DEVICELSHIFTKEYMASK;group=NX_DEVICELSHIFTKEYMASK|NX_DEVICERSHIFTKEYMASK;aggregate=NSEventModifierFlagShift;break;
        case 60:side=NX_DEVICERSHIFTKEYMASK;group=NX_DEVICELSHIFTKEYMASK|NX_DEVICERSHIFTKEYMASK;aggregate=NSEventModifierFlagShift;break;
        case 58:side=NX_DEVICELALTKEYMASK;group=NX_DEVICELALTKEYMASK|NX_DEVICERALTKEYMASK;aggregate=NSEventModifierFlagOption;break;
        case 61:side=NX_DEVICERALTKEYMASK;group=NX_DEVICELALTKEYMASK|NX_DEVICERALTKEYMASK;aggregate=NSEventModifierFlagOption;break;
        case 59:side=NX_DEVICELCTLKEYMASK;group=NX_DEVICELCTLKEYMASK|NX_DEVICERCTLKEYMASK;aggregate=NSEventModifierFlagControl;break;
        case 62:side=NX_DEVICERCTLKEYMASK;group=NX_DEVICELCTLKEYMASK|NX_DEVICERCTLKEYMASK;aggregate=NSEventModifierFlagControl;break;
        default:return;
    }
    uint64_t flags=e.modifierFlags;
    bool down=(flags&aggregate)!=0&&((flags&group)?(flags&side)!=0:
        CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState,e.keyCode));
    if(down==_modifiers[e.keyCode])return;
    _modifiers[e.keyCode]=down;
    _owner->callback(4,0,0,*code,down,nullptr);
}
-(void)releaseInput{_wheel.Reset();[self restoreLocalCursor];_pointerIndicator.hidden=YES;_modifiers.fill(false);_dragging=NO;if(_owner)_owner->callback(5,0,0,0,0,nullptr);}
-(BOOL)resignFirstResponder{[self releaseInput];return [super resignFirstResponder];}
@end
// A small local-only hit target. Dragging never sends remote input and a
// remote drag that started on the video remains owned by the video surface.
@interface NRFullscreenCapsule : NSButton
@property(nonatomic,copy) void (^beginInteraction)(void);
@property(nonatomic,copy) void (^moveBy)(CGFloat delta,BOOL finished);
@end
@implementation NRFullscreenCapsule {
    BOOL _tracking,_dragged;
    CGFloat _startX,_lastX;
}
-(BOOL)acceptsFirstMouse:(NSEvent*)event{return YES;}
-(BOOL)acceptsFirstResponder{return YES;}
-(void)resetCursorRects{[self addCursorRect:self.bounds cursor:NSCursor.pointingHandCursor];}
-(void)mouseDown:(NSEvent*)event{
    if(!self.enabled)return;
    _tracking=YES;_dragged=NO;_startX=_lastX=event.locationInWindow.x;
    if(_beginInteraction)_beginInteraction();
    self.highlighted=YES;
}
-(void)mouseDragged:(NSEvent*)event{
    if(!_tracking)return;
    CGFloat x=event.locationInWindow.x;
    if(!_dragged&&std::abs(x-_startX)<4)return;
    _dragged=YES;
    if(_moveBy)_moveBy(x-_lastX,NO);
    _lastX=x;
}
-(void)mouseUp:(NSEvent*)event{
    if(!_tracking)return;
    _tracking=NO;self.highlighted=NO;
    if(_dragged){if(_moveBy)_moveBy(0,YES);}
    else if(NSPointInRect([self convertPoint:event.locationInWindow fromView:nil],self.bounds))[self performClick:nil];
    else if(_moveBy)_moveBy(0,YES);
}
@end

@interface NRVideoDelegate : NSObject<NSWindowDelegate>
@property(nonatomic) NrMacVideoView* owner;
@property(nonatomic,strong) NRSurface* surface;
@property(nonatomic,strong) NSPopUpButton* mode;
@property(nonatomic,strong) NSSlider* zoom;
@property(nonatomic,strong) NSStackView* zoomGroup;
@property(nonatomic,strong) NSTextField* zoomValue;
@property(nonatomic,strong) NSButton* full;
@property(nonatomic,strong) NSPopUpButton* clipboardMenu;
@property(nonatomic,strong) NSPopUpButton* systemScaleMenu;
@property(nonatomic) uint32_t scaleGeneration;
@property(nonatomic,strong) NSButton* audioMute;
@property(nonatomic,strong) NSButton* control;
@property(nonatomic) BOOL controlPreference;
@property(nonatomic,strong) NSView* toolbarBar;
@property(nonatomic,strong) NSTextField* statusLabel;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* normalLayout;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* fullscreenLayout;
@property(nonatomic,strong) NSStackView* toolbar;
@property(nonatomic,strong) NSView* toolbarSpacer;
@property(nonatomic,strong) NSTextField* panelHeading;
@property(nonatomic,strong) NSTextField* panelStatus;
@property(nonatomic,strong) NRFullscreenCapsule* capsule;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* normalBarLayout;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* panelBarLayout;
@property(nonatomic,strong) NSLayoutConstraint* panelCenter;
@property(nonatomic,strong) NSLayoutConstraint* panelTop;
@property(nonatomic,strong) NSLayoutConstraint* panelWidth;
@property(nonatomic,strong) id panelMonitor;
@property(nonatomic) CGFloat capsulePosition;
@property(nonatomic) BOOL immersive;
@property(nonatomic) BOOL presentationOwned;
@property(nonatomic) BOOL fullscreenTransition;
-(void)releaseFullscreenPresentation;
-(void)closeImmersivePanel:(BOOL)restoreFocus;
-(void)layoutImmersiveChrome;
@end
@implementation NRVideoDelegate
-(NSApplicationPresentationOptions)window:(NSWindow*)window willUseFullScreenPresentationOptions:(NSApplicationPresentationOptions)options{
    // Native fullscreen Space. Hide, rather than auto-hide: reaching any
    // screen edge must remain a remote operation. No kiosk restrictions.
    return NSApplicationPresentationFullScreen|NSApplicationPresentationHideMenuBar|NSApplicationPresentationHideDock;
}
-(void)applyFullscreenPresentation{
    if(!_owner||!_immersive||_fullscreenTransition||!NSApp.active||!_owner->window.keyWindow||
        !(_owner->window.styleMask&NSWindowStyleMaskFullScreen))return;
    // AppKit can finish the Space transition with only FullScreen active.
    // Explicitly apply the policy to this application after the transition.
    const auto desired=NSApplicationPresentationHideMenuBar|NSApplicationPresentationHideDock;
    NSApp.presentationOptions=desired;
    _presentationOwned=YES;
}
-(void)releaseFullscreenPresentation{
    if(!_presentationOwned)return;
    _presentationOwned=NO;
    // AppKit owns the native fullscreen state. Release only the
    // application-scoped presentation request, even during transitions.
    NSApp.presentationOptions=NSApplicationPresentationDefault;
}
-(void)layoutImmersiveChrome{
    if(!_owner||!_immersive)return;
    NSWindow* window=_owner->window;NSView* content=window.contentView;
    NSRect bounds=content.bounds;
    const CGFloat margin=6,width=56,height=18;
    // A camera housing may occupy the middle of a fullscreen display.
    CGFloat inset=0;
    if(window.screen){
        NSRect screenContent=[window convertRectToScreen:[content convertRect:bounds toView:nil]];
        inset=std::max(CGFloat(0),NSMaxY(screenContent)-(NSMaxY(window.screen.frame)-window.screen.safeAreaInsets.top));
    }
    CGFloat available=std::max(CGFloat(0),NSWidth(bounds)-width-2*margin);
    CGFloat left=NSMinX(bounds)+margin+available*_capsulePosition;
    _capsule.frame=NSMakeRect(left,NSMaxY(bounds)-inset-margin-height,width,height);
    CGFloat panelWidth=std::min(CGFloat(340),std::max(CGFloat(1),NSWidth(bounds)-2*margin));
    _panelWidth.constant=panelWidth;
    // Keep the expanded panel entirely within the display even when the
    // capsule has been moved near an edge.
    CGFloat center=std::clamp(NSMidX(_capsule.frame),NSMinX(bounds)+margin+panelWidth/2,
        std::max(NSMinX(bounds)+margin+panelWidth/2,NSMaxX(bounds)-margin-panelWidth/2));
    _panelCenter.constant=center-NSMinX(bounds);
    _panelTop.constant=inset+margin+height+6;
    [window invalidateCursorRectsForView:_capsule];
}
-(void)closeImmersivePanel:(BOOL)restoreFocus{
    if(_panelMonitor){[NSEvent removeMonitor:_panelMonitor];_panelMonitor=nil;}
    if(!_immersive)return;
    _toolbarBar.hidden=YES;
    _capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.down" accessibilityDescription:nil];
    [_capsule setAccessibilityLabel:@"展开远控菜单"];
    if(restoreFocus&&_owner&&_owner->window.keyWindow)[_owner->window makeFirstResponder:_surface];
    [_surface refreshPointer];
}
-(void)toggleImmersivePanel:(id)sender{
    if(!_owner||!_immersive)return;
    if(!_toolbarBar.hidden){[self closeImmersivePanel:YES];return;}
    [_surface releaseInput];
    [_owner->window makeFirstResponder:_capsule];
    _toolbarBar.hidden=NO;
    _capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.up" accessibilityDescription:nil];
    [_capsule setAccessibilityLabel:@"收起远控菜单"];
    [self layoutImmersiveChrome];
    [_owner->window.contentView layoutSubtreeIfNeeded];
    __weak NRVideoDelegate* weakSelf=self;
    _panelMonitor=[NSEvent addLocalMonitorForEventsMatchingMask:
        NSEventMaskLeftMouseDown|NSEventMaskRightMouseDown|NSEventMaskOtherMouseDown|NSEventMaskKeyDown
        handler:^NSEvent*(NSEvent* event){
            NRVideoDelegate* self=weakSelf;
            if(!self||!self.owner||event.window!=self.owner->window)return event;
            if(event.type==NSEventTypeKeyDown){
                if(event.keyCode==53){[self closeImmersivePanel:YES];return nil;}
                return event;
            }
            auto content=self.owner->window.contentView;
            NSPoint point=[content convertPoint:event.locationInWindow fromView:nil];
            if(!NSPointInRect(point,self.toolbarBar.frame)&&!NSPointInRect(point,self.capsule.frame))
                [self closeImmersivePanel:YES];
            return event; // An outside click still belongs to the remote surface.
        }];
}
-(void)moveCapsule:(CGFloat)delta finished:(BOOL)finished{
    if(!_owner||!_immersive)return;
    if(delta!=0){
        [self closeImmersivePanel:NO];
        CGFloat travel=NSWidth(_owner->window.contentView.bounds)-NSWidth(_capsule.frame)-12;
        if(travel>0)_capsulePosition=std::clamp(_capsulePosition+delta/travel,CGFloat(0),CGFloat(1));
        [self layoutImmersiveChrome];
        [_owner->window.contentView layoutSubtreeIfNeeded];
    }
    if(finished){
        [NSUserDefaults.standardUserDefaults setDouble:_capsulePosition forKey:@"FullscreenCapsulePosition"];
        [self closeImmersivePanel:YES];
    }
}
-(void)setImmersiveLayout:(BOOL)enabled{
    if(_immersive==enabled||!_owner)return;
    [_surface releaseInput];
    if(enabled){
        _immersive=YES;
        [NSLayoutConstraint deactivateConstraints:_normalLayout];
        [NSLayoutConstraint deactivateConstraints:_normalBarLayout];
        _toolbarBar.hidden=YES;_statusLabel.hidden=YES;
        _toolbar.orientation=NSUserInterfaceLayoutOrientationVertical;
        _toolbar.alignment=NSLayoutAttributeLeading;
        _toolbar.spacing=8;
        _toolbarSpacer.hidden=YES;_panelHeading.hidden=NO;_panelStatus.hidden=NO;
        _toolbarBar.layer.cornerRadius=12;_toolbarBar.layer.borderWidth=1;
        _toolbarBar.layer.borderColor=rgb(0xdfe5ef).CGColor;
        _capsule.hidden=NO;
        [self layoutImmersiveChrome];
        [NSLayoutConstraint activateConstraints:_panelBarLayout];
        [NSLayoutConstraint activateConstraints:_fullscreenLayout];
    }else{
        [self closeImmersivePanel:NO];
        _immersive=NO;_capsule.hidden=YES;
        [NSLayoutConstraint deactivateConstraints:_fullscreenLayout];
        [NSLayoutConstraint deactivateConstraints:_panelBarLayout];
        _toolbar.orientation=NSUserInterfaceLayoutOrientationHorizontal;
        _toolbar.alignment=NSLayoutAttributeCenterY;
        _toolbar.spacing=10;
        _toolbarSpacer.hidden=NO;_panelHeading.hidden=YES;_panelStatus.hidden=YES;
        _toolbarBar.layer.cornerRadius=0;_toolbarBar.layer.borderWidth=0;
        _toolbarBar.hidden=NO;_statusLabel.hidden=NO;
        [NSLayoutConstraint activateConstraints:_normalBarLayout];
        [NSLayoutConstraint activateConstraints:_normalLayout];
    }
    [_owner->window.contentView layoutSubtreeIfNeeded];
    [_surface updatePixels];
    if(_owner->window.keyWindow)[_owner->window makeFirstResponder:_surface];
}
-(BOOL)windowShouldClose:(NSWindow*)sender{if(_owner)_owner->callback(6,0,0,0,0,nullptr);return NO;}
-(void)windowDidResignKey:(NSNotification*)n{
    [self releaseFullscreenPresentation];[self closeImmersivePanel:NO];[_surface releaseInput];
}
-(void)windowDidBecomeKey:(NSNotification*)n{
    if(_immersive&&_toolbarBar.hidden&&_owner)[_owner->window makeFirstResponder:_surface];
    [self applyFullscreenPresentation];
}
-(void)windowDidResize:(NSNotification*)n{[self layoutImmersiveChrome];}
-(void)windowDidMove:(NSNotification*)n{if(_owner)_owner->callback(7,0,0,0,0,nullptr);}
-(void)windowDidChangeScreen:(NSNotification*)n{if(_owner){[self layoutImmersiveChrome];_owner->hdrAvailable=hdr_screen(_owner->window.screen);_owner->callback(7,0,0,0,0,nullptr);}}
-(void)windowDidChangeBackingProperties:(NSNotification*)n{[_surface updatePixels];}
-(void)windowDidMiniaturize:(NSNotification*)n{if(_owner)_owner->visible=false;[self closeImmersivePanel:NO];[_surface releaseInput];}
-(void)windowDidDeminiaturize:(NSNotification*)n{if(_owner)_owner->visible=true;[_surface updatePixels];}
-(void)scale:(id)sender {
    if(!_owner)return;
    [_surface releaseInput];_owner->presentation->Invalidate();_zoomGroup.hidden=_mode.indexOfSelectedItem!=4;
    _zoom.enabled=!_zoomGroup.hidden;_owner->callback(8,0,0,0,int32_t(_mode.indexOfSelectedItem),nullptr);
}
-(void)zoomChanged:(id)sender {
    _zoomValue.stringValue=[NSString stringWithFormat:@"%d%%",_zoom.intValue];
    if(_owner){[_surface releaseInput];_owner->presentation->Invalidate();_owner->callback(9,0,0,0,_zoom.intValue,nullptr);}
}
-(void)windowWillEnterFullScreen:(NSNotification*)n{_fullscreenTransition=YES;[self setImmersiveLayout:YES];}
-(void)windowDidEnterFullScreen:(NSNotification*)n{
    _fullscreenTransition=NO;_full.title=@"退出全屏";[self setImmersiveLayout:YES];[self layoutImmersiveChrome];
    [self applyFullscreenPresentation];
}
-(void)windowWillExitFullScreen:(NSNotification*)n{
    _fullscreenTransition=YES;[self releaseFullscreenPresentation];[self setImmersiveLayout:NO];
}
-(void)windowDidExitFullScreen:(NSNotification*)n{
    _fullscreenTransition=NO;[self releaseFullscreenPresentation];_full.title=@"全屏";[self setImmersiveLayout:NO];
}
-(void)windowDidFailToEnterFullScreen:(NSWindow*)window{
    _fullscreenTransition=NO;[self releaseFullscreenPresentation];_full.title=@"全屏";[self setImmersiveLayout:NO];
}
-(void)windowDidFailToExitFullScreen:(NSWindow*)window{
    _fullscreenTransition=NO;_full.title=@"退出全屏";[self setImmersiveLayout:YES];[self layoutImmersiveChrome];[self applyFullscreenPresentation];
}
-(void)panChanged:(NSButton*)sender{[_surface releaseInput];_surface.pan=sender.state==NSControlStateValueOn;}
-(void)controlChanged:(NSButton*)sender{if(_owner){_controlPreference=sender.state==NSControlStateValueOn;if(!_controlPreference)[_surface releaseInput];_owner->input=_controlPreference;[_surface refreshPointer];}}
-(void)systemScaleAction:(NSMenuItem*)sender {
    if(!_owner||!_systemScaleMenu.enabled||sender.tag<0||sender.tag>127)return;
    [_surface releaseInput];_owner->callback(13,0,0,_scaleGeneration,int32_t(sender.tag),nullptr);
}
-(void)clipboardAction:(NSMenuItem*)sender {
    if(!_owner||!_clipboardMenu.enabled)return;
    NSInteger index=sender.tag;
    if(index==1||index==2){[_surface releaseInput];_owner->callback(11,0,0,0,index==1?1:0,nullptr);}
}
-(void)toggleAudio:(NSButton*)sender {
    if(!_owner||!sender.enabled)return;
    BOOL mute=![sender.title isEqualToString:@"取消静音"];
    sender.title=mute?@"取消静音":@"静音";_owner->callback(12,0,0,0,mute?1:0,nullptr);
}
-(void)fullscreen:(id)sender{if(_owner){[self closeImmersivePanel:NO];[_owner->window toggleFullScreen:nil];}}
-(void)disconnect:(id)sender{if(_owner)_owner->callback(6,0,0,0,0,nullptr);}
@end

NrMacVideoView* nr_create_video_view(const char* title,NrMacVideoCallback callback){
    // Construction is independent of activation, including the initial
    // layout. The public open entry point presents the completed window.
    if(!NSThread.isMainThread||!callback)return nullptr;
    NSString* t=str(title);
    auto owner=std::make_unique<NrMacVideoView>();owner->callback=callback;
    id<MTLDevice> device=MTLCreateSystemDefaultDevice();if(!device)return nullptr;
    owner->window=[[NSWindow alloc]initWithContentRect:NSMakeRect(0,0,1150,760)
        styleMask:NSWindowStyleMaskTitled|NSWindowStyleMaskClosable|NSWindowStyleMaskMiniaturizable|NSWindowStyleMaskResizable
        backing:NSBackingStoreBuffered defer:NO];
    owner->window.title=t;owner->window.minSize=NSMakeSize(1140,380);
    owner->window.releasedWhenClosed=NO;owner->window.acceptsMouseMovedEvents=YES;
    NRSurface* surface=[[NRSurface alloc]initWithFrame:NSMakeRect(0,0,100,100)];
    surface.owner=owner.get();surface.wantsLayer=YES;
    owner->layer=[CAMetalLayer layer];owner->layer.device=device;owner->layer.pixelFormat=MTLPixelFormatBGRA8Unorm;
    owner->layer.framebufferOnly=NO;owner->layer.maximumDrawableCount=2;owner->layer.allowsNextDrawableTimeout=YES;
    owner->layer.displaySyncEnabled=![NSUserDefaults.standardUserDefaults boolForKey:@"LowLatencyPresentation"];
    surface.layer=owner->layer;owner->surface=surface;
    NRVideoDelegate* delegate=[NRVideoDelegate new];delegate.owner=owner.get();delegate.surface=surface;owner->delegate=delegate;owner->window.delegate=delegate;
    delegate.mode=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];
    [delegate.mode addItemsWithTitles:@[@"自适应",@"实际大小 1:1",@"填充",@"拉伸",@"自定义画面倍率"]];
    delegate.mode.target=delegate;delegate.mode.action=@selector(scale:);
    delegate.zoom=[NSSlider sliderWithValue:100 minValue:25 maxValue:400 target:delegate action:@selector(zoomChanged:)];
    [delegate.zoom.widthAnchor constraintEqualToConstant:110].active=YES;delegate.zoom.enabled=NO;
    delegate.control=[NSButton checkboxWithTitle:@"键鼠控制" target:delegate action:@selector(controlChanged:)];delegate.control.enabled=NO;delegate.controlPreference=YES;
    delegate.zoomValue=caption(@"100%");[delegate.zoomValue.widthAnchor constraintEqualToConstant:39].active=YES;
    delegate.zoomGroup=row(@[delegate.zoom,delegate.zoomValue]);delegate.zoomGroup.hidden=YES;
    delegate.full=button(@"全屏",delegate,@selector(fullscreen:));
    delegate.clipboardMenu=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:YES];
    [delegate.clipboardMenu addItemsWithTitles:@[@"剪贴板",@"发送本机文本",@"接收远端文本"]];
    for(NSInteger i=1;i<=2;++i){
        NSMenuItem* item=[delegate.clipboardMenu itemAtIndex:i];item.tag=i;item.target=delegate;item.action=@selector(clipboardAction:);
    }
    delegate.clipboardMenu.enabled=NO;
    delegate.systemScaleMenu=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:YES];
    [delegate.systemScaleMenu addItemWithTitle:@"系统缩放"];
    delegate.systemScaleMenu.enabled=NO;
    delegate.systemScaleMenu.toolTip=@"调整被控系统显示比例，不改变本地画面倍率";
    delegate.audioMute=button(@"静音",delegate,@selector(toggleAudio:));delegate.audioMute.enabled=NO;
    auto disconnect=button(@"断开桌面",delegate,@selector(disconnect:));disconnect.bezelColor=rgb(0xba4053);
    // Both layouts use the very same live controls. No duplicated scale,
    // permission, mute or input state to synchronize across transitions.
    delegate.panelHeading=heading(@"远程控制",14);
    delegate.panelStatus=caption(@"正在建立远程桌面...");
    delegate.panelStatus.maximumNumberOfLines=4;delegate.panelStatus.selectable=YES;
    delegate.panelStatus.lineBreakMode=NSLineBreakByTruncatingTail;
    [delegate.panelStatus.widthAnchor constraintEqualToConstant:312].active=YES;
    [delegate.panelStatus.heightAnchor constraintEqualToConstant:58].active=YES;
    delegate.toolbarSpacer=spacer();
    auto inputs=row(@[[NSButton checkboxWithTitle:@"拖拽平移" target:delegate action:@selector(panChanged:)],delegate.control]);
    auto actions=row(@[delegate.audioMute,delegate.full,disconnect]);
    auto toolbar=row(@[delegate.panelHeading,delegate.systemScaleMenu,caption(@"画面适配"),delegate.mode,delegate.zoomGroup,
        delegate.toolbarSpacer,inputs,delegate.clipboardMenu,actions,delegate.panelStatus]);
    toolbar.detachesHiddenViews=YES;toolbar.spacing=10;delegate.toolbar=toolbar;
    delegate.panelHeading.hidden=YES;delegate.panelStatus.hidden=YES;
    owner->status=caption(@"正在建立远程桌面...");owner->status.textColor=rgb(0xd6e0f0);
    auto content=owner->window.contentView;content.appearance=[NSAppearance appearanceNamed:NSAppearanceNameAqua];
    content.wantsLayer=YES;content.layer.backgroundColor=rgb(0x172238).CGColor;
    auto bar=painted(0xffffff);bar.translatesAutoresizingMaskIntoConstraints=NO;fill(bar,toolbar,12);
    toolbar.translatesAutoresizingMaskIntoConstraints=NO;surface.translatesAutoresizingMaskIntoConstraints=NO;
    owner->status.translatesAutoresizingMaskIntoConstraints=NO;
    [content addSubview:surface];[content addSubview:owner->status];[content addSubview:bar positioned:NSWindowAbove relativeTo:surface];
    delegate.toolbarBar=bar;delegate.statusLabel=owner->status;
    auto capsule=[[NRFullscreenCapsule alloc]initWithFrame:NSMakeRect(0,0,56,18)];
    capsule.bordered=NO;capsule.imagePosition=NSImageOnly;
    capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.down" accessibilityDescription:nil];
    capsule.contentTintColor=NSColor.whiteColor;
    capsule.wantsLayer=YES;capsule.layer.backgroundColor=[NSColor colorWithWhite:0.08 alpha:0.80].CGColor;
    capsule.layer.cornerRadius=9;capsule.toolTip=@"点击展开远控菜单，左右拖动调整位置";
    [capsule setAccessibilityLabel:@"展开远控菜单"];capsule.hidden=YES;
    capsule.target=delegate;capsule.action=@selector(toggleImmersivePanel:);
    __weak NRVideoDelegate* weakDelegate=delegate;
    capsule.beginInteraction=^{
        NRVideoDelegate* d=weakDelegate;
        if(d&&d.owner){[d.surface releaseInput];[d.owner->window makeFirstResponder:d.capsule];}
    };
    capsule.moveBy=^(CGFloat delta,BOOL finished){[weakDelegate moveCapsule:delta finished:finished];};
    delegate.capsule=capsule;
    id saved=[NSUserDefaults.standardUserDefaults objectForKey:@"FullscreenCapsulePosition"];
    CGFloat position=[saved isKindOfClass:NSNumber.class]?[saved doubleValue]:0.5;
    delegate.capsulePosition=std::isfinite(position)?std::clamp(position,CGFloat(0),CGFloat(1)):0.5;
    [content addSubview:capsule positioned:NSWindowAbove relativeTo:bar];
    delegate.normalBarLayout=@[
        [bar.heightAnchor constraintEqualToConstant:48],
        [bar.leadingAnchor constraintEqualToAnchor:content.leadingAnchor],
        [bar.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [bar.topAnchor constraintEqualToAnchor:content.topAnchor]];
    delegate.panelCenter=[bar.centerXAnchor constraintEqualToAnchor:content.leadingAnchor];
    delegate.panelTop=[bar.topAnchor constraintEqualToAnchor:content.topAnchor constant:30];
    delegate.panelWidth=[bar.widthAnchor constraintEqualToConstant:340];
    delegate.panelBarLayout=@[delegate.panelCenter,delegate.panelTop,delegate.panelWidth];
    [NSLayoutConstraint activateConstraints:delegate.normalBarLayout];
    [NSLayoutConstraint activateConstraints:@[
        [surface.leadingAnchor constraintEqualToAnchor:content.leadingAnchor],
        [surface.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [owner->status.leadingAnchor constraintEqualToAnchor:content.leadingAnchor constant:10],
        [owner->status.trailingAnchor constraintEqualToAnchor:content.trailingAnchor constant:-10],
        [owner->status.bottomAnchor constraintEqualToAnchor:content.bottomAnchor constant:-8]]];
    delegate.normalLayout=@[[surface.topAnchor constraintEqualToAnchor:bar.bottomAnchor],
        [surface.bottomAnchor constraintEqualToAnchor:owner->status.topAnchor constant:-8]];
    delegate.fullscreenLayout=@[[surface.topAnchor constraintEqualToAnchor:content.topAnchor],
        [surface.bottomAnchor constraintEqualToAnchor:content.bottomAnchor]];
    [NSLayoutConstraint activateConstraints:delegate.normalLayout];
    [owner->window center];
    [content layoutSubtreeIfNeeded];[surface updatePixels];
    owner->hdrAvailable=hdr_screen(owner->window.screen);return owner.release();
}
NrMacVideoView* nr_mac_ui_video_open(const char* title,NrMacVideoCallback callback){
    __block NrMacVideoView* result=nullptr;
    main_sync(^{
        result=nr_create_video_view(title,callback);if(!result)return;
        activeVideoLayer=result->layer;
        [result->window makeKeyAndOrderFront:nil];[result->window makeFirstResponder:result->surface];
        [result->window.contentView layoutSubtreeIfNeeded];[(NRSurface*)result->surface updatePixels];
        result->hdrAvailable=hdr_screen(result->window.screen);
    });
    return result;
}
uint32_t nr_mac_display_hdr(uint32_t display){
    __block bool supported=false;main_sync(^{
        for(NSScreen* screen in NSScreen.screens){
            NSNumber* id=screen.deviceDescription[@"NSScreenNumber"];
            if(id&&id.unsignedIntValue==display){supported=hdr_screen(screen);break;}
        }
    });return supported?1u:0u;
}
int32_t nr_mac_ui_video_colour(NrMacVideoView* v,uint32_t hdr){
    if(!v||hdr>1)return -1;
    __block int32_t result=-2;main_sync(^{
        v->hdrAvailable=hdr_screen(v->window.screen);
        if(hdr&&!v->hdrAvailable)return;
        auto color=CGColorSpaceCreateWithName(hdr?kCGColorSpaceExtendedLinearSRGB:kCGColorSpaceSRGB);
        if(!color)return;
        v->layer.pixelFormat=hdr?MTLPixelFormatRGBA16Float:MTLPixelFormatBGRA8Unorm;
        v->layer.colorspace=color;
        v->layer.wantsExtendedDynamicRangeContent=hdr!=0;
        CGColorSpaceRelease(color);result=0;
    });return result;
}
void nr_mac_ui_video_close(NrMacVideoView* v){if(!v)return;main_sync(^{
    v->visible=false;v->input=false;v->presentation->Invalidate();
    if(activeVideoLayer==v->layer)activeVideoLayer=nil;
    [(NRSurface*)v->surface releaseInput];
    auto delegate=(NRVideoDelegate*)v->delegate;[delegate releaseFullscreenPresentation];[delegate closeImmersivePanel:NO];
    ((NRSurface*)v->surface).owner=nullptr;delegate.owner=nullptr;
    v->window.delegate=nil;[v->window close];delete v;
});}
void nr_mac_ui_video_status(NrMacVideoView* v,const char* text){if(!v)return;NSString* s=str(text);
    main_sync(^{
        v->status.stringValue=s?:@"";
        auto info=((NRVideoDelegate*)v->delegate).panelStatus;
        info.stringValue=s?:@"";info.toolTip=info.stringValue;
    });}
void nr_mac_ui_video_input(NrMacVideoView* v,uint32_t enabled){if(!v)return;main_sync(^{
    auto d=(NRVideoDelegate*)v->delegate;
    if(!enabled)[d.surface releaseInput];
    d.control.enabled=enabled!=0;
    bool active=enabled&&d.controlPreference;
    d.control.state=active?NSControlStateValueOn:NSControlStateValueOff;v->input=active;[d.surface refreshPointer];
});}
void nr_mac_ui_video_cursor(NrMacVideoView* v,uint32_t enabled,uint32_t visible,uint32_t on_display,
    int32_t x,int32_t y,uint64_t shape,uint32_t width,uint32_t height,uint32_t hx,uint32_t hy,const uint8_t* rgba,uint32_t length){
    if(!v)return;main_sync(^{
        [(NRSurface*)v->surface cursorState:enabled!=0 visible:visible!=0 onDisplay:on_display!=0 x:x y:y
            shape:shape width:width height:height hotspotX:hx hotspotY:hy rgba:rgba length:length];
    });
}
void nr_mac_ui_video_audio(NrMacVideoView* v,uint32_t enabled,uint32_t muted){
    if(!v)return;main_sync(^{auto b=((NRVideoDelegate*)v->delegate).audioMute;b.enabled=enabled!=0;b.title=muted?@"取消静音":@"静音";});
}
void nr_mac_ui_video_system_scale(NrMacVideoView* v,const char* value){
    if(!v||!value)return;
    NSString* s=str(value);
    main_sync(^{
        NSData* data=[s dataUsingEncoding:NSUTF8StringEncoding];
        NSDictionary* d=data?[NSJSONSerialization JSONObjectWithData:data options:0 error:nil]:nil;
        auto delegate=(NRVideoDelegate*)v->delegate;auto menu=delegate.systemScaleMenu;
        [menu removeAllItems];[menu addItemWithTitle:d[@"title"]?:@"系统缩放"];
        delegate.scaleGeneration=[d[@"generation"] unsignedIntValue];
        NSArray* options=d[@"options"];
        if(![options isKindOfClass:NSArray.class]){menu.enabled=NO;return;}
        [menu addItemWithTitle:[d[@"mode"] boolValue]?@"macOS 逻辑桌面（原生采集模式）":@"系统比例（保持分辨率）"];
        menu.lastItem.enabled=NO;
        menu.autoenablesItems=NO;
        for(NSUInteger i=0;i<options.count&&i<128;++i){
            NSDictionary* option=options[i];
            [menu addItemWithTitle:option[@"label"]];
            auto item=menu.lastItem;item.tag=i;item.target=delegate;item.action=@selector(systemScaleAction:);item.enabled=YES;
            item.state=[option[@"current"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        }
        if([d[@"dynamic"] boolValue]){
            [menu addItemWithTitle:[d[@"mode"] boolValue]?@"手动选择 HiDPI 后暂停分辨率跟随":@"手动比例不影响分辨率跟随"];menu.lastItem.enabled=NO;
        }
        menu.enabled=[d[@"enabled"] boolValue]&&options.count>=2;
    });
}
void nr_mac_ui_video_clipboard(NrMacVideoView* v,uint32_t enabled){
    if(!v)return;
    main_sync(^{((NRVideoDelegate*)v->delegate).clipboardMenu.enabled=enabled!=0;});
}
int32_t nr_mac_ui_video_size(NrMacVideoView* v,uint32_t* width,uint32_t* height){
    if(!v||!width||!height)return -1;*width=v->width;*height=v->height;return 0;
}
int32_t nr_mac_ui_video_display(NrMacVideoView* v,NrMacDisplay* display){
    if(!v||!display)return -1;__block BOOL ok=NO;
    main_sync(^{NSNumber* id=v->window.screen.deviceDescription[@"NSScreenNumber"];if(id)ok=nr_read_display(id.unsignedIntValue,*display);});
    return ok?0:-2;
}
