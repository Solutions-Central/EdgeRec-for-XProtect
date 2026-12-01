#include "live.h"

#include "common.h"

struct LiveRing {
    GMutex lock;
    GCond cond;
    guint cap;
    LiveFrame** slots;
    guint64 next;     /* seq the next pushed frame gets */
    guint64 last_key; /* seq of the newest keyframe */
    gboolean have_key;
};

LiveRing* live_ring_new(guint capacity) {
    LiveRing* r = g_new0(LiveRing, 1);
    g_mutex_init(&r->lock);
    g_cond_init(&r->cond);
    r->cap   = capacity;
    r->slots = g_new0(LiveFrame*, capacity);
    return r;
}

void live_ring_free(LiveRing* r) {
    if (!r)
        return;
    for (guint i = 0; i < r->cap; i++)
        live_frame_unref(r->slots[i]);
    g_free(r->slots);
    g_cond_clear(&r->cond);
    g_mutex_clear(&r->lock);
    g_free(r);
}

LiveFrame* live_frame_new(gint64 ts_us, guint32 flags, guint32 size) {
    LiveFrame* f = g_malloc(sizeof(LiveFrame) + size);
    f->refs      = 1;
    f->seq       = 0;
    f->ts_us     = ts_us;
    f->flags     = flags;
    f->size      = size;
    f->gen       = 0;
    return f;
}

LiveFrame* live_frame_ref(LiveFrame* f) {
    g_atomic_int_inc(&f->refs);
    return f;
}

void live_frame_unref(LiveFrame* f) {
    if (f && g_atomic_int_dec_and_test(&f->refs))
        g_free(f);
}

void live_ring_push(LiveRing* r, LiveFrame* f) {
    g_mutex_lock(&r->lock);
    f->seq          = r->next;
    LiveFrame** slot = &r->slots[f->seq % r->cap];
    LiveFrame* old   = *slot;
    *slot            = f;
    if (f->flags & ERS_FLAG_KEY) {
        r->last_key = f->seq;
        r->have_key = TRUE;
    }
    r->next++;
    g_cond_broadcast(&r->cond);
    g_mutex_unlock(&r->lock);
    live_frame_unref(old);
}

guint64 live_ring_next_seq(LiveRing* r) {
    g_mutex_lock(&r->lock);
    guint64 s = r->next;
    g_mutex_unlock(&r->lock);
    return s;
}

guint64 live_ring_key_at_or_before(LiveRing* r, gint64 ts_us) {
    g_mutex_lock(&r->lock);
    guint64 result     = r->next;
    guint64 oldest_key = G_MAXUINT64;
    guint64 first      = r->next > r->cap ? r->next - r->cap : 0;
    for (guint64 s = r->next; s > first; s--) {
        LiveFrame* f = r->slots[(s - 1) % r->cap];
        if (!f || f->seq != s - 1 || !(f->flags & ERS_FLAG_KEY))
            continue;
        oldest_key = s - 1;
        if (f->ts_us <= ts_us) {
            result     = s - 1;
            oldest_key = G_MAXUINT64;
            break;
        }
    }
    if (oldest_key != G_MAXUINT64)
        result = oldest_key; /* every keyframe held is newer: start at the oldest */
    g_mutex_unlock(&r->lock);
    return result;
}

guint64 live_ring_start_seq(LiveRing* r) {
    g_mutex_lock(&r->lock);
    guint64 s = r->next;
    if (r->have_key && r->next - r->last_key <= r->cap)
        s = r->last_key;
    g_mutex_unlock(&r->lock);
    return s;
}

LiveFrame* live_ring_get(LiveRing* r, guint64 seq, gint timeout_ms, gboolean* evicted) {
    LiveFrame* f    = NULL;
    gint64 deadline = g_get_monotonic_time() + (gint64)timeout_ms * 1000;
    *evicted        = FALSE;
    g_mutex_lock(&r->lock);
    while (seq >= r->next) {
        if (!g_cond_wait_until(&r->cond, &r->lock, deadline)) {
            g_mutex_unlock(&r->lock);
            return NULL;
        }
    }
    if (r->next - seq > r->cap) {
        *evicted = TRUE;
    } else {
        f = r->slots[seq % r->cap];
        g_atomic_int_inc(&f->refs);
    }
    g_mutex_unlock(&r->lock);
    return f;
}
