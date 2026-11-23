#include "video.h"

#include <string.h>
#include <syslog.h>

#include "common.h"
#include "tracks.h"
#include "vdo-channel.h"
#include "vdo-error.h"
#include "vdo-map.h"
#include "vdo-stream.h"
#include "vdo-types.h"

static VdoStream* stream    = NULL;
static GThread* thread      = NULL;
static gint running         = 0;
static gint failed          = 0;
static GMainLoop* main_loop = NULL;
static VideoConfig config;

static GMutex stats_lock;
static VideoStats stats;
static gint64 window_start = 0;
static guint64 window_bytes = 0;

/* The camera's full resolution in its native aspect ratio (follows the sensor's capture mode). */
static gboolean native_resolution(guint* width, guint* height) {
    GError* error   = NULL;
    gboolean found  = FALSE;
    VdoChannel* ch  = vdo_channel_get(1, &error);
    if (!ch) {
        syslog(LOG_WARNING, "Cannot query video channel 1: %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return FALSE;
    }
    VdoMap* filter = vdo_map_new();
    vdo_map_set_string(filter, "aspect_ratio", "native");
    vdo_map_set_string(filter, "select", "max");
    VdoResolutionSet* set = vdo_channel_get_resolutions(ch, filter, &error);
    if (set && set->count > 0) {
        *width  = set->resolutions[0].width;
        *height = set->resolutions[0].height;
        found   = TRUE;
    } else {
        syslog(LOG_WARNING, "Cannot read native resolutions: %s", error ? error->message : "none listed");
        g_clear_error(&error);
    }
    g_free(set);
    g_object_unref(filter);
    g_object_unref(ch);
    return found;
}

static VdoStream* create_stream(gboolean with_rate_settings, GError** error) {
    VdoMap* settings = vdo_map_new();
    vdo_map_set_uint32(settings, "format", config.h265 ? VDO_FORMAT_H265 : VDO_FORMAT_H264);
    guint width = config.width, height = config.height;
    if ((width == 0 || height == 0) && !native_resolution(&width, &height))
        width = height = 0; /* let the camera pick its default */
    if (width > 0 && height > 0) {
        VdoPair32u resolution = {.w = width, .h = height};
        vdo_map_set_pair32u(settings, "resolution", resolution);
    }
    if (with_rate_settings) {
        vdo_map_set_double(settings, "framerate", config.fps);
        vdo_map_set_uint32(settings, "gop_length", config.gop);
        vdo_map_set_uint32(settings, "zip.strength", config.zip_strength);
        vdo_map_set_uint32(settings, "zip.fps_mode", 0); /* keep the frame rate fixed */
        vdo_map_set_uint32(settings, "zip.gop_mode", config.dynamic_gop ? 1 : 0);
        if (config.dynamic_gop)
            vdo_map_set_uint32(settings, "zip.max_gop_length", config.max_gop);
    }
    VdoStream* s = vdo_stream_new(settings, NULL, error);
    g_object_unref(settings);
    return s;
}

/* Copies a whole encoded frame. Streams are opened without "frame.chunks", so buffers are contiguous; a sparse
 * buffer (e.g. one chunk per H.265 tile) is still handled by taking every chunk until an empty one. */
static LiveFrame* copy_frame(VdoBuffer* buffer) {
    VdoFrame* frame   = vdo_buffer_get_frame(buffer);
    VdoFrameType type = vdo_frame_get_frame_type(frame);
    gboolean key      = type == VDO_FRAME_TYPE_H264_IDR || type == VDO_FRAME_TYPE_H264_I ||
                   type == VDO_FRAME_TYPE_H265_IDR || type == VDO_FRAME_TYPE_H265_I;
    gsize size = vdo_frame_get_size(frame);
    if (size == 0 || size > ERS_MAX_FRAME)
        return NULL;
    guint64 utc_us = vdo_frame_get_utc_timestamp(frame);
    LiveFrame* f   = live_frame_new((gint64)utc_us, key ? ERS_FLAG_KEY : 0u, (guint32)size);

    if (vdo_buffer_is_contiguous(buffer)) {
        gconstpointer data = vdo_buffer_get_data(buffer);
        if (!data) {
            live_frame_unref(f);
            return NULL;
        }
        memcpy(f->data, data, size);
        return f;
    }

    gsize off = 0;
    for (;;) {
        GError* error  = NULL;
        VdoChunk chunk = vdo_frame_take_chunk(frame, &error);
        if (chunk.type == VDO_CHUNK_ERROR || off + chunk.size > size) {
            g_clear_error(&error);
            live_frame_unref(f);
            return NULL;
        }
        if (chunk.size == 0)
            break;
        memcpy(f->data + off, chunk.data, chunk.size);
        off += chunk.size;
    }
    f->size = (guint32)off;
    return f;
}

static void account(const LiveFrame* f) {
    gint64 now = g_get_monotonic_time();
    g_mutex_lock(&stats_lock);
    stats.frames++;
    if (f->flags & ERS_FLAG_KEY)
        stats.keyframes++;
    if (window_start == 0)
        window_start = now;
    window_bytes += f->size;
    if (now - window_start >= 2 * G_USEC_PER_SEC) {
        guint64 elapsed   = (guint64)(now - window_start);
        stats.bitrate_bps = (guint32)(window_bytes * 8u * G_USEC_PER_SEC / elapsed);
        window_start      = now;
        window_bytes      = 0;
    }
    g_mutex_unlock(&stats_lock);
}

/* Creates and starts the stream. Only the capture thread touches `stream`. */
static gboolean open_stream(gboolean log_failure) {
    GError* error = NULL;
    VdoStream* s  = create_stream(TRUE, &error);
    if (!s) {
        if (log_failure)
            syslog(LOG_WARNING,
                   "Video stream with rate settings refused (%s); trying camera defaults",
                   error ? error->message : "unknown error");
        g_clear_error(&error);
        s = create_stream(FALSE, &error);
    }
    if (!s) {
        if (log_failure)
            syslog(LOG_ERR, "Cannot create video stream (will retry): %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return FALSE;
    }
    if (!vdo_stream_start(s, &error)) {
        if (log_failure)
            syslog(LOG_ERR, "Cannot start video stream (will retry): %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        g_object_unref(s);
        return FALSE;
    }
    VdoMap* info = vdo_stream_get_info(s, &error);
    g_mutex_lock(&stats_lock);
    stats.codec = config.h265 ? ERS_CODEC_H265 : ERS_CODEC_H264;
    if (info) {
        stats.width  = vdo_map_get_uint32(info, "width", 0);
        stats.height = vdo_map_get_uint32(info, "height", 0);
        stats.fps    = vdo_map_get_double(info, "framerate", 0.0);
        g_object_unref(info);
    } else {
        g_clear_error(&error);
    }
    writer_set_format(track_writer(TRACK_VIDEO), stats.codec, stats.width, stats.height, stats.fps);
    if (config.dynamic_gop)
        syslog(LOG_INFO,
               "Video: %s %ux%u at %.2f fps, Zipstream %u, dynamic GOP %u..%u frames",
               config.h265 ? "H.265" : "H.264",
               stats.width,
               stats.height,
               stats.fps,
               config.zip_strength,
               config.gop,
               config.max_gop);
    else
        syslog(LOG_INFO,
               "Video: %s %ux%u at %.2f fps, Zipstream %u, keyframe every %u frames",
               config.h265 ? "H.265" : "H.264",
               stats.width,
               stats.height,
               stats.fps,
               config.zip_strength,
               config.gop);
    g_mutex_unlock(&stats_lock);
    stream = s;
    return TRUE;
}

static void close_stream(void) {
    if (stream) {
        g_object_unref(stream);
        stream = NULL;
    }
}

/* Sleeps up to ms, returning early when stopping. */
static void nap(guint ms) {
    for (guint waited = 0; waited < ms && g_atomic_int_get(&running); waited += 100)
        g_usleep(100 * 1000);
}

/* The camera may stop its video input at any time (another client changing the capture mode, a rotation change,
 * maintenance). Capture then reopens the stream instead of exiting, so storage and the API stay up. */
static gpointer capture_thread(gpointer data) {
    (void)data;
    TrackWriter* writer = track_writer(TRACK_VIDEO);
    LiveRing* ring      = track_ring(TRACK_VIDEO);
    guint failures      = 0;
    while (g_atomic_int_get(&running)) {
        if (!stream) {
            if (!open_stream(failures % 30 == 0)) {
                failures++;
                nap(failures < 5 ? 1000 : 2000);
                continue;
            }
            if (failures)
                syslog(LOG_INFO, "Video stream reopened after %u attempt(s)", failures);
            failures = 0;
        }
        GError* error     = NULL;
        VdoBuffer* buffer = vdo_stream_get_buffer(stream, &error);
        if (!buffer) {
            if (g_error_matches(error, VDO_ERROR, VDO_ERROR_NO_DATA)) {
                g_clear_error(&error);
                continue;
            }
            if (g_atomic_int_get(&running))
                syslog(LOG_WARNING, "Video stream interrupted (%s); reopening", error ? error->message : "unknown error");
            g_clear_error(&error);
            close_stream();
            nap(500);
            continue;
        }
        LiveFrame* f = copy_frame(buffer);
        if (!vdo_stream_buffer_unref(stream, &buffer, &error))
            g_clear_error(&error);
        if (!f)
            continue;
        account(f);
        writer_append(writer, f->ts_us, f->flags, f->data, f->size);
        live_ring_push(ring, f);
    }
    close_stream();
    return NULL;
}

gboolean video_start(const VideoConfig* cfg, GMainLoop* loop) {
    config    = *cfg;
    main_loop = loop;
    g_atomic_int_set(&running, 1);
    thread = g_thread_new("video", capture_thread, NULL);
    return TRUE;
}

void video_stop(void) {
    g_atomic_int_set(&running, 0);
    if (thread) {
        g_thread_join(thread);
        thread = NULL;
    }
}

gboolean video_failed(void) {
    return g_atomic_int_get(&failed) != 0;
}

void video_stats(VideoStats* out) {
    g_mutex_lock(&stats_lock);
    *out = stats;
    g_mutex_unlock(&stats_lock);
}
