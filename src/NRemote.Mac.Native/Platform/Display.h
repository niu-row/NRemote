#pragma once
#include "../Interop/nremote_mac.h"
#include <CoreGraphics/CoreGraphics.h>
bool nr_read_display(CGDirectDisplayID id,NrMacDisplay& result);
bool nr_same_display(const NrMacDisplay& expected);
