#pragma once
#include <stdint.h>

// Local monotonic intervals only. No timestamps from different machines
// are subtracted, and no sample contains screen or input contents.
typedef struct NrTimingSample {
    uint64_t count,total_us,max_us,p95_upper_us;
} NrTimingSample;
typedef struct NrMediaTiming {
    NrTimingSample capture,encode,send,receive_queue,decode,display_queue,present,arrival_to_present;
    NrTimingSample drawable_wait,render_work,callback_delay;
    uint64_t superseded;
} NrMediaTiming;
