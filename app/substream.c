#include "substream.h"

#include <string.h>
#include <syslog.h>

#include "common.h"
#include "vdo-error.h"
#include "vdo-map.h"
#include "vdo-stream.h"
#include "video.h"
#include "videoenc.h"

#define SUB_AUTO_MAX_PIXELS 1000000u                    /* "auto": the largest native-aspect size below 1 MP */
#define SUB_IDLE_US         (10 * G_USEC_PER_SEC)       /* keep encoding this long after the last client leaves */
#define SUB_RING_FRAMES     256                         /* holds a whole dynamic GOP at sub stream frame rates */
#define FORMAT_SLOTS        8

static GMutex lock;
static GCond changed; /* clients arrived, or the encoder started */
static LiveRing* ring       = NULL;
static GThread* thread      = NULL;
static gint running         = 0;
static gint want_keyframe   = 0;
static gint want_reopen     = 0;
static gint clients         = 0; /* under lock */
static gint64 last_leave_us = 0; /* monotonic, under lock */
static SubStats stats;           /* under lock */

/* Formats by generation, as for the recording stream (video.c), under lock. */
static ErsHeader formats[FORMAT_SLOTS];
static guint32 format_gen = 0;

/* The encoder settings: the recording stream's (GOP, Zipstream, compression, profile) with the sub stream's codec,
 * size and frame rate, and variable bitrate (a bitrate target set for the recording stream does not fit). */
static void sub_config(VideoConfig* cfg) {
    video_get_config(cfg);
    cfg->h265         = cfg->sub_h265;
    cfg->fps          = cfg->sub_fps;
    cfg->rc_mode      = 1; /* VBR */
    cfg->bitrate_kbps = 0;
    guint w = cfg->sub_width, h = cfg->sub_height;
    if ((w == 0 || h == 0) && !video_resolution_below(SUB_AUTO_MAX_PIXELS, &w, &h)) {
        w = 640;
        h = 480;
    }
    cfg->width  = w;
    cfg->height = h;
}

static void nap(guint ms) {
    for (guint waited = 0; waited < ms && g_atomic_int_get(&running); waited += 100)
        g_usleep(100 * 1000);
}

static VdoStream* open_sub(gboolean log_failure, guint32* gen) {
    GError* error = NULL;
    VideoConfig cfg;
    sub_config(&cfg);
    VdoStream* s = video_create_stream(&cfg, TRUE, &error);
    if (!s) {
        g_clear_error(&error);
        s = video_create_stream(&cfg, FALSE, &error);
    }
    if (s && !vdo_stream_start(s, &error)) {
        g_object_unref(s);
        s = NULL;
    }
    if (!s) {
        if (log_failure)
            syslog(LOG_WARNING, "Cannot start the live sub stream (will retry): %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return NULL;
    }
    guint width = cfg.width, height = cfg.height;
    gdouble fps   = cfg.fps;
    VdoMap* info  = vdo_stream_get_info(s, &error);
    if (info) {
        width  = vdo_map_get_uint32(info, "width", width);
        height = vdo_map_get_uint32(info, "height", height);
        fps    = vdo_map_get_double(info, "framerate", fps);
        g_object_unref(info);
    } else {
        g_clear_error(&error);
    }
    guint32 codec     = cfg.h265 ? ERS_CODEC_H265 : ERS_CODEC_H264;
    guint32 fps_milli = (guint32)(fps * 1000.0 + 0.5);
    g_mutex_lock(&lock);
    const ErsHeader* cur = &formats[format_gen % FORMAT_SLOTS];
    if (format_gen == 0 || cur->codec != codec || cur->width != width || cur->height != height || cur->fps_milli != fps_milli) {
        format_gen++;
        formats[format_gen % FORMAT_SLOTS] =
            (ErsHeader){.codec = codec, .width = (guint16)width, .height = (guint16)height, .fps_milli = fps_milli};
    }
    *gen         = format_gen;
    stats.codec  = codec;
    stats.width  = width;
    stats.height = height;
    stats.fps    = fps;
    stats.active = TRUE;
    g_cond_broadcast(&changed);
    g_mutex_unlock(&lock);
    syslog(LOG_INFO, "Live sub stream on: %s %ux%u at %.2f fps", cfg.h265 ? "H.265" : "H.264", width, height, fps);
    return s;
}

static void close_sub(VdoStream** s, const gchar* why) {
    if (!*s)
        return;
    g_object_unref(*s);
    *s = NULL;
    g_mutex_lock(&lock);
    stats.active = FALSE;
    g_mutex_unlock(&lock);
    syslog(LOG_INFO, "Live sub stream off (%s)", why);
}

static gpointer sub_thread(gpointer data) {
    (void)data;
    VdoStream* s      = NULL;
    guint32 gen       = 0;
    guint failures    = 0;
    while (g_atomic_int_get(&running)) {
        if (!s) {
            g_mutex_lock(&lock);
            while (g_atomic_int_get(&running) && clients == 0)
                g_cond_wait_until(&changed, &lock, g_get_monotonic_time() + G_USEC_PER_SEC);
            g_mutex_unlock(&lock);
            if (!g_atomic_int_get(&running))
                break;
            g_atomic_int_set(&want_reopen, 0);
            s = open_sub(failures % 30 == 0, &gen);
            if (!s) {
                failures++;
                nap(2000);
                continue;
            }
            failures = 0;
        }
        if (g_atomic_int_compare_and_exchange(&want_reopen, 1, 0)) {
            close_sub(&s, "settings changed");
            continue;
        }
        g_mutex_lock(&lock);
        gboolean idle = clients == 0 && g_get_monotonic_time() - last_leave_us > SUB_IDLE_US;
        g_mutex_unlock(&lock);
        if (idle) {
            close_sub(&s, "no viewers");
            continue;
        }
        GError* error = NULL;
        if (g_atomic_int_compare_and_exchange(&want_keyframe, 1, 0) && !vdo_stream_force_key_frame(s, &error))
            g_clear_error(&error);
        VdoBuffer* buffer = vdo_stream_get_buffer(s, &error);
        if (!buffer) {
            if (g_error_matches(error, VDO_ERROR, VDO_ERROR_NO_DATA)) {
                g_clear_error(&error);
                continue;
            }
            syslog(LOG_WARNING, "Live sub stream interrupted (%s); reopening", error ? error->message : "unknown error");
            g_clear_error(&error);
            close_sub(&s, "interrupted");
            nap(500);
            continue;
        }
        LiveFrame* f = video_copy_frame(buffer, gen);
        if (!vdo_stream_buffer_unref(s, &buffer, &error))
            g_clear_error(&error);
        if (!f)
            continue;
        g_mutex_lock(&lock);
        stats.frames++;
        g_mutex_unlock(&lock);
        live_ring_push(ring, f);
    }
    close_sub(&s, "app stopping");
    return NULL;
}

void substream_start(void) {
    ring = live_ring_new(SUB_RING_FRAMES);
    g_atomic_int_set(&running, 1);
    thread = g_thread_new("substream", sub_thread, NULL);
}

void substream_stop(void) {
    g_atomic_int_set(&running, 0);
    g_mutex_lock(&lock);
    g_cond_broadcast(&changed);
    g_mutex_unlock(&lock);
    if (thread) {
        g_thread_join(thread);
        thread = NULL;
    }
    if (ring) {
        live_ring_free(ring);
        ring = NULL;
    }
}

LiveRing* substream_ring(void) {
    return ring;
}

void substream_client_add(gint timeout_ms) {
    g_mutex_lock(&lock);
    clients++;
    g_cond_broadcast(&changed);
    gint64 deadline = g_get_monotonic_time() + (gint64)timeout_ms * 1000;
    while (!stats.active && g_atomic_int_get(&running))
        if (!g_cond_wait_until(&changed, &lock, deadline))
            break;
    g_mutex_unlock(&lock);
}

void substream_client_remove(void) {
    g_mutex_lock(&lock);
    if (clients > 0)
        clients--;
    last_leave_us = g_get_monotonic_time();
    g_mutex_unlock(&lock);
}

guint32 substream_live_header(guint8* out) {
    g_mutex_lock(&lock);
    ErsHeader h = formats[format_gen % FORMAT_SLOTS];
    guint32 gen = format_gen;
    g_mutex_unlock(&lock);
    if (gen == 0)
        h.codec = ERS_CODEC_H264; /* not started yet; the first frames end this stream and the client reconnects */
    h.start_us = 0;
    ers_encode_header(&h, out);
    return gen;
}

void substream_force_keyframe(void) {
    g_atomic_int_set(&want_keyframe, 1);
}

void substream_settings_changed(void) {
    g_atomic_int_set(&want_reopen, 1);
}

void substream_stats(SubStats* out) {
    g_mutex_lock(&lock);
    *out         = stats;
    out->clients = clients;
    g_mutex_unlock(&lock);
    if (!out->active) {
        /* Report what the encoder would open with, so XProtect knows the size before anyone watches. */
        VideoConfig cfg;
        sub_config(&cfg);
        out->codec  = cfg.h265 ? ERS_CODEC_H265 : ERS_CODEC_H264;
        out->width  = cfg.width;
        out->height = cfg.height;
        out->fps    = cfg.fps;
    }
}
