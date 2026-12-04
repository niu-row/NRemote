#include "../Interop/nremote_mac.h"
#include "../UI/UiCommon.h"
#include <CoreGraphics/CGSession.h>
#include <cstring>

using nr::ui::main_sync;

namespace {
bool clipboard_console_active(){
    auto session=CGSessionCopyCurrentDictionary();if(!session)return false;
    bool ok=CFDictionaryGetValue(session,kCGSessionOnConsoleKey)==kCFBooleanTrue&&
        CFDictionaryGetValue(session,kCGSessionLoginDoneKey)==kCFBooleanTrue;
    CFRelease(session);return ok;
}
}
int32_t nr_mac_clipboard_read(uint8_t* data,uint32_t capacity,uint32_t* count) {
    if(!data||!count||capacity==0||capacity>128*1024)return -1;
    *count=0;__block int32_t result=1;
    main_sync(^{
        @autoreleasepool {
            if(!clipboard_console_active()){result=-4;return;}
            NSPasteboard* board=NSPasteboard.generalPasteboard;
            if(![board.types containsObject:NSPasteboardTypeString])return;
            NSString* text=[board stringForType:NSPasteboardTypeString];
            if(!text.length)return;
            NSUInteger length=[text lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
            if(!length||length>capacity){result=-2;return;}
            NSData* bytes=[text dataUsingEncoding:NSUTF8StringEncoding allowLossyConversion:NO];
            if(!bytes||bytes.length!=length||memchr(bytes.bytes,0,length)){result=-3;return;}
            memcpy(data,bytes.bytes,length);*count=uint32_t(length);result=0;
        }
    });
    return result;
}
int32_t nr_mac_clipboard_write(const uint8_t* data,uint32_t count) {
    if(!data||!count||count>128*1024||memchr(data,0,count))return -1;
    __block int32_t result=-2;
    main_sync(^{
        @autoreleasepool {
            if(!clipboard_console_active()){result=-4;return;}
            NSString* text=[[NSString alloc]initWithBytes:data length:count encoding:NSUTF8StringEncoding];
            if(!text.length)return;
            NSPasteboard* board=NSPasteboard.generalPasteboard;
            [board clearContents];
            result=[board setString:text forType:NSPasteboardTypeString]?0:-3;
        }
    });
    return result;
}
