#include "align.h"

#include <stdlib.h>
#include <string.h>

#include "video.h"

#define SAMPLES        64                     /* recent metadata delays kept */
#define MIN_SAMPLES    4                      /* fewer than this: no basis for a delay yet */
#define MARGIN_US      (100 * 1000)           /* metadata should arrive this much before its frame */
#define MAX_DELAY_US   (2 * G_USEC_PER_SEC)   /* never hold live video longer than this */
#define UPDATE_US      (5 * G_USEC_PER_SEC)   /* how often the delay is reconsidered */
#define STEP_US        (100 * 1000)           /* largest change per update, so viewers never see a jump */

static GMutex lock;
static gint64 lags[SAMPLES];
static guint count = 0; /* samples stored (up to SAMPLES) */
static guint next  = 0; /* where the next sample goes */
static gint64 p90  = 0;
static gint64 delay = -1; /* -1: not decided yet */
static gint64 updated = 0;

void align_note_meta(gint64 lag_us) {
    if (lag_us < 0 || lag_us > 10 * G_USEC_PER_SEC)
        return; /* clock step or stale message */
    g_mutex_lock(&lock);
    lags[next] = lag_us;
    next       = (next + 1) % SAMPLES;
    if (count < SAMPLES)
        count++;
    g_mutex_unlock(&lock);
}

static int cmp_i64(const void* a, const void* b) {
    gint64 x = *(const gint64*)a, y = *(const gint64*)b;
    return x < y ? -1 : x > y;
}

/* Called with the lock held. */
static void update_locked(gint64 now) {
    if (delay >= 0 && now - updated < UPDATE_US)
        return;
    updated = now;
    if (count < MIN_SAMPLES) {
        p90 = 0;
        if (delay < 0)
            delay = 0;
        return;
    }
    gint64 sorted[SAMPLES];
    memcpy(sorted, lags, count * sizeof sorted[0]);
    qsort(sorted, count, sizeof sorted[0], cmp_i64);
    p90           = sorted[MIN(count - 1, (count * 9) / 10)];
    gint64 target = MIN(p90 + MARGIN_US, (gint64)MAX_DELAY_US);
    if (delay < 0 || delay == 0)
        delay = target; /* first decision: go straight there */
    else if (target > delay)
        delay = MIN(target, delay + STEP_US);
    else
        delay = MAX(target, delay - STEP_US);
}

gint64 align_live_delay_us(void) {
    VideoConfig cfg;
    video_get_config(&cfg);
    if (!cfg.live_align)
        return 0;
    g_mutex_lock(&lock);
    update_locked(g_get_monotonic_time());
    gint64 d = delay;
    g_mutex_unlock(&lock);
    return d;
}

void align_stats(gint64* meta_lag_us, gint64* live_delay_us, guint* samples) {
    VideoConfig cfg;
    video_get_config(&cfg);
    g_mutex_lock(&lock);
    update_locked(g_get_monotonic_time());
    *meta_lag_us   = p90;
    *live_delay_us = cfg.live_align ? MAX(delay, (gint64)0) : 0;
    *samples       = count;
    g_mutex_unlock(&lock);
}
