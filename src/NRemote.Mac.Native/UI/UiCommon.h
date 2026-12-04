#pragma once
#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#include <cstdint>

namespace nr::ui {
inline NSString* str(const char* s){return s?[NSString stringWithUTF8String:s]:@"";}
inline NSString* json(id obj){
    NSData* data=[NSJSONSerialization dataWithJSONObject:obj options:0 error:nil];
    return data?[[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding]:@"{}";
}
inline id parse(NSString* s){return [NSJSONSerialization JSONObjectWithData:[s dataUsingEncoding:NSUTF8StringEncoding] options:0 error:nil];}
inline void main_sync(dispatch_block_t block){if(NSThread.isMainThread)block();else dispatch_sync(dispatch_get_main_queue(),block);}
inline bool hdr_screen(NSScreen* screen){
    return screen&&screen.maximumPotentialExtendedDynamicRangeColorComponentValue>1.0;
}
inline NSTextField* label(NSString* text){
    NSTextField* field=[NSTextField labelWithString:text];
    field.lineBreakMode=NSLineBreakByWordWrapping;field.maximumNumberOfLines=0;return field;
}
inline NSButton* button(NSString* title,id target,SEL action){
    NSButton* b=[NSButton buttonWithTitle:title target:target action:action];b.bezelStyle=NSBezelStyleRounded;return b;
}
inline NSColor* rgb(uint32_t value){return [NSColor colorWithSRGBRed:((value>>16)&255)/255.0 green:((value>>8)&255)/255.0 blue:(value&255)/255.0 alpha:1];}
inline NSColor* accent(){return rgb(0x4161e8);}
inline NSTextField* caption(NSString* value){auto f=label(value);f.font=[NSFont systemFontOfSize:12];f.textColor=rgb(0x64748b);return f;}
inline NSTextField* heading(NSString* value,CGFloat size=16){auto f=label(value);f.font=[NSFont systemFontOfSize:size weight:NSFontWeightSemibold];f.textColor=rgb(0x172238);return f;}
inline NSView* painted(uint32_t color,CGFloat radius=0,bool border=false){
    NSView* view=[NSView new];view.wantsLayer=YES;view.layer.backgroundColor=rgb(color).CGColor;
    view.layer.cornerRadius=radius;if(border){view.layer.borderWidth=1;view.layer.borderColor=rgb(0xdfe5ef).CGColor;}
    return view;
}
inline NSView* spacer(){auto v=[NSView new];[v setContentHuggingPriority:NSLayoutPriorityDefaultLow forOrientation:NSLayoutConstraintOrientationHorizontal];return v;}
inline NSImageView* symbol(NSString* name,NSColor* color,CGFloat size){
    auto image=[NSImage imageWithSystemSymbolName:name accessibilityDescription:nil]?:[NSImage imageWithSystemSymbolName:@"desktopcomputer" accessibilityDescription:nil];
    auto config=[NSImageSymbolConfiguration configurationWithPointSize:size weight:NSFontWeightMedium];
    NSImageView* v=[NSImageView imageViewWithImage:[image imageWithSymbolConfiguration:config]?:image];
    v.contentTintColor=color;[v.widthAnchor constraintEqualToConstant:size+4].active=YES;
    [v.heightAnchor constraintEqualToConstant:size+4].active=YES;return v;
}
inline NSButton* primary(NSString* title,id target,SEL action){
    auto b=button(title,target,action);b.bezelColor=accent();b.controlSize=NSControlSizeLarge;
    [b.heightAnchor constraintGreaterThanOrEqualToConstant:34].active=YES;return b;
}
inline NSButton* navButton(NSString* title,NSString* imageName,NSInteger tag,id target,SEL action){
    auto b=[NSButton buttonWithTitle:title target:target action:action];b.bordered=NO;
    b.tag=tag;b.alignment=NSTextAlignmentLeft;b.imagePosition=NSImageLeft;
    b.image=[NSImage imageWithSystemSymbolName:imageName accessibilityDescription:nil];
    b.contentTintColor=rgb(0xaebbd0);b.font=[NSFont systemFontOfSize:13 weight:NSFontWeightMedium];
    b.wantsLayer=YES;b.layer.cornerRadius=8;
    [b.heightAnchor constraintEqualToConstant:36].active=YES;
    [b setAccessibilityLabel:title];return b;
}
inline NSStackView* row(NSArray<NSView*>* views){
    auto s=[NSStackView stackViewWithViews:views];s.orientation=NSUserInterfaceLayoutOrientationHorizontal;
    s.spacing=8;s.alignment=NSLayoutAttributeCenterY;return s;
}
inline NSStackView* column(NSArray<NSView*>* views){
    auto s=[NSStackView stackViewWithViews:views];s.orientation=NSUserInterfaceLayoutOrientationVertical;
    s.spacing=12;s.alignment=NSLayoutAttributeLeading;return s;
}
inline void fill(NSView* parent,NSView* child,CGFloat margin){
    child.translatesAutoresizingMaskIntoConstraints=NO;[parent addSubview:child];
    [NSLayoutConstraint activateConstraints:@[
        [child.leadingAnchor constraintEqualToAnchor:parent.leadingAnchor constant:margin],
        [child.trailingAnchor constraintEqualToAnchor:parent.trailingAnchor constant:-margin],
        [child.topAnchor constraintEqualToAnchor:parent.topAnchor constant:margin],
        [child.bottomAnchor constraintEqualToAnchor:parent.bottomAnchor constant:-margin]]];
}
void SetLowLatencyPresentation(bool enabled);
}
