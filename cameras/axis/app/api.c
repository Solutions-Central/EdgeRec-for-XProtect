#include "api.h"

#include <errno.h>
#include <stdlib.h>
#include <string.h>
#include <syslog.h>

#include "activity.h"
#include "align.h"
#include "civetweb.h"
#include "common.h"
#include "config.h"
#include "segstore.h"
#include "substream.h"
#include "tracks.h"
#include "video.h"

/* Bound to loopback only: every request must come through the camera's reverse proxy,
 * which enforces the access level declared in manifest.json. */
#define API_LISTEN    "127.0.0.1:2101"
#define API_PREFIX    "/local/edgerec_axis/api"
#define LIVE_WAIT_MS  2000
#define MAX_LIST      50000u
#define DEFAULT_GAP_US (1500 * 1000)
#define KEYFRAME_WAIT_US (1500 * 1000)
#define MAX_STAT_BUCKETS 2000

static struct mg_context* ctx = NULL;
static gint stopping          = 0;
static gint live_clients      = 0;

static int send_json(struct mg_connection* conn, GString* body) {
    mg_send_http_ok(conn, "application/json", (long long)body->len);
    mg_write(conn, body->str, body->len);
    g_string_free(body, TRUE);
    return 200;
}

static int send_error(struct mg_connection* conn, int status, const char* message) {
    mg_send_http_error(conn, status, "%s", message);
    return status;
}

static gboolean query_var(const struct mg_request_info* ri, const char* name, char* buf, size_t len) {
    if (!ri->query_string)
        return FALSE;
    return mg_get_var(ri->query_string, strlen(ri->query_string), name, buf, len) > 0;
}

static gboolean i64_param(const struct mg_request_info* ri, const char* name, gint64* out) {
    char buf[32];
    if (!query_var(ri, name, buf, sizeof buf))
        return FALSE;
    char* end = NULL;
    errno     = 0;
    long long v = strtoll(buf, &end, 10);
    if (errno != 0 || end == buf || *end != '\0')
        return FALSE;
    *out = (gint64)v;
    return TRUE;
}

/* track=video|scene|objtrack, default video. Returns -1 for an unknown name. */
static gint track_param(const struct mg_request_info* ri) {
    char buf[16];
    if (!query_var(ri, "track", buf, sizeof buf))
        return TRACK_VIDEO;
    return track_from_name(buf);
}

static int h_status(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    VideoStats vs;
    StoreStats ss;
    video_stats(&vs);
    segstore_stats(TRACK_VIDEO, &ss);
    GString* j = g_string_new(NULL);
    g_string_append_printf(j, "{\"version\":\"%s\",\"now_us\":%" G_GINT64_FORMAT ",", EDGEREC_AXIS_VERSION, g_get_real_time());
    g_string_append_printf(j,
                           "\"video\":{\"codec\":\"%s\",\"width\":%u,\"height\":%u,\"fps\":%.3f,"
                           "\"bitrate_bps\":%u,\"frames\":%" G_GUINT64_FORMAT ",\"keyframes\":%" G_GUINT64_FORMAT ","
                           "\"recording\":%s,\"settings_refused\":%s,\"write_dropped\":%" G_GUINT64_FORMAT ","
                           "\"codec_requested\":\"%s\",\"codec_fallback\":%s},",
                           codec_name(vs.codec),
                           vs.width,
                           vs.height,
                           vs.fps,
                           vs.bitrate_bps,
                           vs.frames,
                           vs.keyframes,
                           vs.recording ? "true" : "false",
                           vs.settings_refused ? "true" : "false",
                           vs.write_dropped,
                           codec_name(vs.codec_requested),
                           vs.codec_fallback ? "true" : "false");
    gint64 meta_lag_us = 0, live_delay_us = 0;
    guint align_samples = 0;
    align_stats(&meta_lag_us, &live_delay_us, &align_samples);
    SubStats sub;
    substream_stats(&sub);
    g_string_append_printf(j,
                           "\"sub\":{\"codec\":\"%s\",\"width\":%u,\"height\":%u,\"fps\":%.3f,\"active\":%s,\"clients\":%d,"
                           "\"frames\":%" G_GUINT64_FORMAT "},",
                           codec_name(sub.codec),
                           sub.width,
                           sub.height,
                           sub.fps,
                           sub.active ? "true" : "false",
                           sub.clients,
                           sub.frames);
    g_string_append_printf(j,
                           "\"live\":{\"metadata_delay_ms\":%" G_GINT64_FORMAT ",\"video_delay_ms\":%" G_GINT64_FORMAT
                           ",\"samples\":%u},",
                           meta_lag_us / 1000,
                           live_delay_us / 1000,
                           align_samples);
    g_string_append_printf(j,
                           "\"storage\":{\"open\":%s,\"disk_total\":%" G_GUINT64_FORMAT ",\"disk_free\":%" G_GUINT64_FORMAT
                           ",\"deleted_segments\":%" G_GUINT64_FORMAT "},\"tracks\":{",
                           ss.open ? "true" : "false",
                           ss.disk_total,
                           ss.disk_free,
                           ss.deleted_total);
    for (guint t = 0; t < TRACK_COUNT; t++) {
        WriterStats ws;
        writer_stats(track_writer(t), &ws);
        segstore_stats(t, &ss);
        g_string_append_printf(j,
                               "%s\"%s\":{\"segments\":%u,\"oldest_us\":%" G_GINT64_FORMAT ",\"newest_us\":%" G_GINT64_FORMAT
                               ",\"bytes\":%" G_GUINT64_FORMAT ",\"records\":%" G_GUINT64_FORMAT ",\"last_record_us\":%" G_GINT64_FORMAT
                               ",\"segments_written\":%" G_GUINT64_FORMAT ",\"write_errors\":%" G_GUINT64_FORMAT "}",
                               t ? "," : "",
                               track_name(t),
                               ss.count,
                               ss.oldest_us,
                               ss.newest_us,
                               ss.bytes,
                               ws.records,
                               ws.last_us,
                               ws.segments,
                               ws.write_errors);
    }
    VideoConfig cfg;
    video_get_config(&cfg);
    g_string_append(j, "},\"settings\":{");
    config_append_json(j, &cfg);
    g_string_append(j, "}}");
    return send_json(conn, j);
}

/* GET stats?from=<us>&bucket=<s>&count=<n> -> {"from_us":..,"bucket_s":..,"bytes":[..],"video_s":[..]}: per bucket, the
 * bytes the recordings on the card take (all tracks) and the seconds of video recorded. Only what is still on the card
 * counts: buckets older than the oldest recording are 0. */
static int h_stats(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint64 from = 0, bucket_s = 3600, count = 24;
    if (!i64_param(ri, "from", &from))
        return send_error(conn, 400, "from (UTC microseconds) required");
    i64_param(ri, "bucket", &bucket_s);
    i64_param(ri, "count", &count);
    if (bucket_s < 60 || bucket_s > 7 * 86400 || count < 1 || count > MAX_STAT_BUCKETS)
        return send_error(conn, 400, "bucket must be 60..604800 seconds and count 1..2000");
    gdouble* bytes   = g_new0(gdouble, (gsize)count);
    gdouble* seconds = g_new0(gdouble, (gsize)count);
    for (guint t = 0; t < TRACK_COUNT; t++)
        segstore_histogram(t, from, bucket_s * G_USEC_PER_SEC, (guint)count, bytes, t == TRACK_VIDEO ? seconds : NULL);
    GString* j = g_string_new(NULL);
    g_string_append_printf(j, "{\"from_us\":%" G_GINT64_FORMAT ",\"bucket_s\":%" G_GINT64_FORMAT ",\"bytes\":[", from, bucket_s);
    for (gint64 i = 0; i < count; i++)
        g_string_append_printf(j, "%s%.0f", i ? "," : "", bytes[i]);
    g_string_append(j, "],\"video_s\":[");
    for (gint64 i = 0; i < count; i++)
        g_string_append_printf(j, "%s%.0f", i ? "," : "", seconds[i]);
    g_string_append(j, "]}");
    g_free(bytes);
    g_free(seconds);
    return send_json(conn, j);
}

/* GET recordings?track=&from=&to=&limit= -> {"track":..,"segments":[[start_us,end_us,bytes],...],"truncated":bool} */
static int h_recordings(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint t                           = track_param(ri);
    if (t < 0)
        return send_error(conn, 400, "unknown track");
    gint64 from = G_MININT64, to = G_MAXINT64, limit = MAX_LIST;
    i64_param(ri, "from", &from);
    i64_param(ri, "to", &to);
    if (!i64_param(ri, "limit", &limit) || limit < 1 || limit > MAX_LIST)
        limit = MAX_LIST;
    gboolean truncated = FALSE;
    GArray* a          = segstore_query((guint)t, from, to, (guint)limit, &truncated);
    GString* j         = g_string_new(NULL);
    g_string_append_printf(j, "{\"track\":\"%s\",\"segments\":[", track_name((guint)t));
    for (guint i = 0; i < a->len; i++) {
        const SegInfo* s = &g_array_index(a, SegInfo, i);
        g_string_append_printf(j,
                               "%s[%" G_GINT64_FORMAT ",%" G_GINT64_FORMAT ",%" G_GUINT64_FORMAT "]",
                               i ? "," : "",
                               s->start_us,
                               s->end_us,
                               s->bytes);
    }
    g_string_append_printf(j, "],\"truncated\":%s}", truncated ? "true" : "false");
    g_array_free(a, TRUE);
    return send_json(conn, j);
}

/* GET ranges?track=&from=&to=&gap_ms= -> {"track":..,"ranges":[[start_us,end_us],...]}
 * Segments closer than gap_ms (default 1500) are merged into one recorded range. */
static int h_ranges(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint t                           = track_param(ri);
    if (t < 0)
        return send_error(conn, 400, "unknown track");
    gint64 from = G_MININT64, to = G_MAXINT64, gap_ms = 0;
    i64_param(ri, "from", &from);
    i64_param(ri, "to", &to);
    gint64 gap_us = i64_param(ri, "gap_ms", &gap_ms) && gap_ms >= 0 ? gap_ms * 1000 : DEFAULT_GAP_US;
    gboolean truncated = FALSE;
    GArray* a          = segstore_query((guint)t, from, to, G_MAXUINT, &truncated);
    GString* j         = g_string_new(NULL);
    g_string_append_printf(j, "{\"track\":\"%s\",\"ranges\":[", track_name((guint)t));
    guint n = 0;
    for (guint i = 0; i < a->len;) {
        gint64 rs = g_array_index(a, SegInfo, i).start_us;
        gint64 re = g_array_index(a, SegInfo, i).end_us;
        for (i++; i < a->len && g_array_index(a, SegInfo, i).start_us - re <= gap_us; i++)
            re = MAX(re, g_array_index(a, SegInfo, i).end_us);
        g_string_append_printf(j, "%s[%" G_GINT64_FORMAT ",%" G_GINT64_FORMAT "]", n++ ? "," : "", rs, re);
    }
    g_string_append(j, "]}");
    g_array_free(a, TRUE);
    return send_json(conn, j);
}

/* GET segment?track=&start=<exact start_us> or &at=<any time> -> the segment file (see docs/FORMAT.md). */
static int h_segment(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint t                           = track_param(ri);
    if (t < 0)
        return send_error(conn, 400, "unknown track");
    gint64 v    = 0;
    gchar* path = NULL;
    if (i64_param(ri, "start", &v))
        path = segstore_segment_path((guint)t, v, NULL);
    else if (i64_param(ri, "at", &v))
        path = segstore_segment_at((guint)t, v, NULL);
    else
        return send_error(conn, 400, "start or at required");
    if (!path)
        return send_error(conn, 404, "no such segment");
    mg_send_mime_file(conn, path, "application/octet-stream");
    g_free(path);
    return 200;
}

static gchar* read_body(struct mg_connection* conn) {
    const struct mg_request_info* ri = mg_get_request_info(conn);
    long long len                    = ri->content_length;
    if (len <= 0 || len > 65536)
        return g_strdup("");
    gchar* buf    = g_malloc0((gsize)len + 1);
    long long got = 0;
    while (got < len) {
        int n = mg_read(conn, buf + got, (size_t)(len - got));
        if (n <= 0)
            break;
        got += n;
    }
    buf[got] = '\0';
    return buf;
}

static int send_config(struct mg_connection* conn, const VideoConfig* cfg, gboolean changed) {
    VideoStats vs;
    video_stats(&vs);
    guint nw = 0, nh = 0;
    video_native_resolution(&nw, &nh);
    GString* j = g_string_new("{");
    config_append_json(j, cfg);
    g_string_append_printf(j, ",\"native\":\"%ux%u\",\"resolutions\":", nw, nh);
    video_append_resolutions(j);
    g_string_append_printf(j,
                           ",\"changed\":%s,\"settings_refused\":%s}",
                           changed ? "true" : "false",
                           vs.settings_refused ? "true" : "false");
    return send_json(conn, j);
}

/* GET config -> the recording stream settings and what the camera offers.
 * POST config with form fields (or query parameters) -> changes the given settings, saved on the camera. */
static int h_config(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    VideoConfig cfg;
    video_get_config(&cfg);
    if (g_strcmp0(ri->request_method, "GET") == 0)
        return send_config(conn, &cfg, FALSE);
    if (g_strcmp0(ri->request_method, "POST") != 0 && g_strcmp0(ri->request_method, "PUT") != 0)
        return send_error(conn, 405, "use GET or POST");

    gchar* body  = read_body(conn);
    GString* err = g_string_new(NULL);
    gboolean any = FALSE;
    for (const gchar* const* k = config_keys; *k; k++) {
        char val[64];
        int n = mg_get_var(body, strlen(body), *k, val, sizeof val);
        if (n <= 0 && ri->query_string)
            n = mg_get_var(ri->query_string, strlen(ri->query_string), *k, val, sizeof val);
        if (n > 0) {
            any = TRUE;
            config_set(&cfg, *k, val, err);
        }
    }
    g_free(body);
    if (!any)
        g_string_append(err, "no settings given; ");
    if (err->len == 0)
        config_check(&cfg, err);
    if (err->len == 0 && cfg.width && cfg.height) {
        GString* offered = g_string_new(NULL);
        video_append_resolutions(offered);
        gchar want[32];
        g_snprintf(want, sizeof want, "\"%ux%u\"", cfg.width, cfg.height);
        if (!strstr(offered->str, want))
            g_string_append_printf(err, "resolution %ux%u is not offered by this camera; ", cfg.width, cfg.height);
        g_string_free(offered, TRUE);
    }
    if (err->len) {
        int status = send_error(conn, 400, err->str);
        g_string_free(err, TRUE);
        return status;
    }
    g_string_free(err, TRUE);

    gboolean changed = video_set_config(&cfg);
    if (changed) {
        config_save(&cfg);
        GString* j = g_string_new(NULL);
        config_append_json(j, &cfg);
        syslog(LOG_INFO, "Stream settings changed: %s", j->str);
        g_string_free(j, TRUE);
    }
    return send_config(conn, &cfg, changed);
}

/* GET activity?from=&to=&kinds=people|vehicles|both&gap_ms= -> {"ranges":[[start_us,end_us,kinds],...]}:
 * periods when the scene analytics saw people (kinds bit 1) and/or vehicles (bit 2). */
static int h_activity(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint64 from = G_MININT64, to = G_MAXINT64, gap_ms = 0;
    i64_param(ri, "from", &from);
    i64_param(ri, "to", &to);
    gint64 gap_us = i64_param(ri, "gap_ms", &gap_ms) && gap_ms >= 0 ? gap_ms * 1000 : 0;
    guint kinds   = TRIGGER_PEOPLE | TRIGGER_VEHICLES;
    char buf[16];
    if (query_var(ri, "kinds", buf, sizeof buf)) {
        if (g_ascii_strcasecmp(buf, "people") == 0)
            kinds = TRIGGER_PEOPLE;
        else if (g_ascii_strcasecmp(buf, "vehicles") == 0)
            kinds = TRIGGER_VEHICLES;
        else if (g_ascii_strcasecmp(buf, "both") != 0)
            return send_error(conn, 400, "kinds must be people, vehicles or both");
    }
    GString* j = g_string_new(NULL);
    activity_append_json(j, from, to, kinds, gap_us);
    return send_json(conn, j);
}

/* POST keyframe -> asks the encoder for a keyframe now. */
static int h_keyframe(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    video_force_keyframe();
    return send_json(conn, g_string_new("{\"requested\":true}"));
}

static gboolean send_record(struct mg_connection* conn, gint64 ts_us, guint32 flags, const guint8* data, guint32 size) {
    guint8 rb[ERS_RECORD_SIZE];
    ers_encode_record(ts_us, size, flags, rb);
    if (mg_send_chunk(conn, (const char*)rb, ERS_RECORD_SIZE) <= 0)
        return FALSE;
    return size == 0 || mg_send_chunk(conn, (const char*)data, size) > 0;
}

/* Waits until capture time + the live alignment delay. FALSE if the app is stopping. */
static gboolean hold_frame(gint64 ts_us) {
    gint64 delay = align_live_delay_us();
    if (delay <= 0)
        return TRUE;
    gint64 due = MIN(ts_us + delay, g_get_real_time() + 2 * G_USEC_PER_SEC); /* bounded against clock steps */
    for (;;) {
        if (g_atomic_int_get(&stopping))
            return FALSE;
        gint64 wait = due - g_get_real_time();
        if (wait <= 0)
            return TRUE;
        g_usleep((gulong)MIN(wait, (gint64)(100 * 1000)));
    }
}

/* GET live?track=[&stream=sub] -> chunked stream: segment header (start 0), then records as they arrive.
 * Video starts at the newest keyframe. Idle streams get an empty heartbeat record every 2 s. stream=sub (video only)
 * is the smaller live-only stream (substream.h). */
static int h_live(struct mg_connection* conn, void* cbdata) {
    (void)cbdata;
    const struct mg_request_info* ri = mg_get_request_info(conn);
    gint t                           = track_param(ri);
    if (t < 0)
        return send_error(conn, 400, "unknown track");
    gboolean sub = FALSE;
    char sbuf[8];
    if (query_var(ri, "stream", sbuf, sizeof sbuf)) {
        if (t != TRACK_VIDEO || g_ascii_strcasecmp(sbuf, "sub") != 0)
            return send_error(conn, 400, "stream must be sub, with track=video");
        sub = TRUE;
    }
    const gchar* name = sub ? "video (sub)" : track_name((guint)t);
    LiveRing* ring    = sub ? substream_ring() : track_ring((guint)t);
    guint8 hb[ERS_HEADER_SIZE];
    guint32 gen = 0;
    if (sub) {
        substream_client_add(3000); /* starts the encoder; the header then describes its frames */
        gen = substream_live_header(hb);
    } else if (t == TRACK_VIDEO) {
        gen = video_live_header(hb);
    } else {
        writer_header(track_writer((guint)t), 0, hb);
    }
    mg_send_http_ok(conn, "application/octet-stream", -1);
    if (mg_send_chunk(conn, (const char*)hb, ERS_HEADER_SIZE) <= 0) {
        if (sub)
            substream_client_remove();
        return 200;
    }
    gint clients = g_atomic_int_add(&live_clients, 1) + 1;
    syslog(LOG_INFO, "Live %s: client connected (%d live client(s))", name, clients);
    guint64 sent_records = 0;
    gint64 started       = g_get_monotonic_time();
    guint64 seq          = live_ring_start_seq(ring);
    /* Video: ask the encoder for a fresh keyframe and start the client on it, so the picture comes up at once
     * even with a long dynamic GOP. If it does not arrive quickly, fall back to the newest keyframe held. */
    gboolean wait_key   = t == TRACK_VIDEO;
    gint64 key_deadline = started + KEYFRAME_WAIT_US;
    if (wait_key) {
        seq = live_ring_next_seq(ring);
        if (sub)
            substream_force_keyframe();
        else
            video_force_keyframe();
    }
    while (!g_atomic_int_get(&stopping)) {
        gboolean evicted = FALSE;
        LiveFrame* f     = live_ring_get(ring, seq, LIVE_WAIT_MS, &evicted);
        if (evicted) {
            seq = live_ring_start_seq(ring);
            continue;
        }
        if (f && f->gen != gen) {
            gboolean newer = f->gen > gen;
            seq            = f->seq + 1;
            live_frame_unref(f);
            if (!newer)
                continue; /* left over from the previous format */
            /* The encoder reopened with another codec, size or frame rate, so this stream's header no longer fits.
             * End the stream; the client reconnects and gets the new header. */
            syslog(LOG_INFO, "Live %s: stream format changed; closing so the client reconnects", name);
            break;
        }
        if (f && wait_key && !(f->flags & ERS_FLAG_KEY)) {
            seq = f->seq + 1;
            live_frame_unref(f);
            if (g_get_monotonic_time() > key_deadline) {
                wait_key = FALSE;
                seq      = live_ring_start_seq(ring);
                syslog(LOG_WARNING, "Live video: no fresh keyframe in time; starting at the newest one held");
            }
            continue;
        }
        wait_key = FALSE;
        if (!f) {
            if (!send_record(conn, g_get_real_time(), ERS_FLAG_HEARTBEAT, NULL, 0))
                break;
            continue;
        }
        /* Line up live boxes: after the first picture, send each frame only once its scene metadata is out. */
        if (t == TRACK_VIDEO && sent_records > 0 && !hold_frame(f->ts_us)) {
            live_frame_unref(f);
            break;
        }
        gboolean sent = send_record(conn, f->ts_us, f->flags, f->data, f->size);
        seq           = f->seq + 1;
        live_frame_unref(f);
        if (!sent)
            break;
        sent_records++;
    }
    mg_send_chunk(conn, "", 0);
    if (sub)
        substream_client_remove();
    clients = g_atomic_int_add(&live_clients, -1) - 1;
    syslog(LOG_INFO,
           "Live %s: client left after %" G_GINT64_FORMAT " s, %" G_GUINT64_FORMAT " records (%d live client(s))",
           name,
           (g_get_monotonic_time() - started) / G_USEC_PER_SEC,
           sent_records,
           clients);
    return 200;
}

gboolean api_start(void) {
    const char* options[] = {"listening_ports", API_LISTEN, "num_threads", "16", "request_timeout_ms", "20000", NULL};
    struct mg_callbacks callbacks;
    memset(&callbacks, 0, sizeof callbacks);
    mg_init_library(0);
    ctx = mg_start(&callbacks, NULL, options);
    if (!ctx) {
        syslog(LOG_ERR, "Cannot start HTTP API on %s", API_LISTEN);
        mg_exit_library();
        return FALSE;
    }
    mg_set_request_handler(ctx, API_PREFIX "/status", h_status, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/recordings", h_recordings, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/ranges", h_ranges, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/segment", h_segment, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/live", h_live, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/config", h_config, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/keyframe", h_keyframe, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/activity", h_activity, NULL);
    mg_set_request_handler(ctx, API_PREFIX "/stats", h_stats, NULL);
    syslog(LOG_INFO, "HTTP API listening on %s", API_LISTEN);
    return TRUE;
}

void api_stop(void) {
    g_atomic_int_set(&stopping, 1);
    if (ctx) {
        mg_stop(ctx);
        ctx = NULL;
        mg_exit_library();
    }
}
