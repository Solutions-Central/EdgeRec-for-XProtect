#include "meta.h"

#include <mdb/connection.h>
#include <mdb/error.h>
#include <mdb/message.h>
#include <mdb/subscriber.h>
#include <mdb/subscriber_config.h>
#include <string.h>
#include <syslog.h>
#include <time.h>

#include "activity.h"
#include "align.h"
#include "common.h"
#include "tracks.h"
#include "video.h"

typedef struct {
    guint track;
    const char* topic;
    mdb_subscriber_config_t* config;
    mdb_subscriber_t* subscriber;
} MetaSub;

/* Source "1" is video channel 1. */
#define META_SOURCE "1"

static MetaSub subs[] = {
    {TRACK_SCENE, "com.axis.analytics_scene_description.v0.beta", NULL, NULL},
    {TRACK_OBJTRACK, "com.axis.consolidated_track.v1.beta", NULL, NULL},
};

static mdb_connection_t* connection = NULL;

static void on_connection_error(const mdb_error_t* error, void* user_data) {
    (void)user_data;
    syslog(LOG_ERR, "Message broker connection error: %s", error->message);
}

/* Which trigger kinds a scene frame contains, from the observations' class types. */
static guint detected_kinds(const gchar* json, gsize len) {
    static const gchar* const people[]   = {"\"type\":\"Human\"", "\"type\":\"Face\""};
    static const gchar* const vehicles[] = {"\"type\":\"Car\"", "\"type\":\"Bus\"", "\"type\":\"Truck\"",
                                            "\"type\":\"Vehicle\"", "\"type\":\"Bike\"", "\"type\":\"Bicycle\"",
                                            "\"type\":\"Motorcycle\"", "\"type\":\"LicensePlate\""};
    guint kinds = 0;
    for (gsize i = 0; i < G_N_ELEMENTS(people) && !(kinds & TRIGGER_PEOPLE); i++)
        if (g_strstr_len(json, (gssize)len, people[i]))
            kinds |= TRIGGER_PEOPLE;
    for (gsize i = 0; i < G_N_ELEMENTS(vehicles) && !(kinds & TRIGGER_VEHICLES); i++)
        if (g_strstr_len(json, (gssize)len, vehicles[i]))
            kinds |= TRIGGER_VEHICLES;
    return kinds;
}

static void on_message(const mdb_message_t* message, void* user_data) {
    const MetaSub* sub                  = user_data;
    const struct timespec* ts           = mdb_message_get_timestamp(message);
    const mdb_message_payload_t* payload = mdb_message_get_payload(message);
    if (!ts || !payload || !payload->data || payload->size == 0 || payload->size > ERS_MAX_FRAME)
        return;
    /* Message timestamps are CLOCK_MONOTONIC; convert to UTC with the current offset. */
    gint64 mono_us = (gint64)ts->tv_sec * G_USEC_PER_SEC + ts->tv_nsec / 1000;
    gint64 utc_us  = mono_us + (g_get_real_time() - g_get_monotonic_time());
    guint32 size   = (guint32)payload->size;

    if (sub->track == TRACK_SCENE) {
        guint kinds = detected_kinds((const gchar*)payload->data, payload->size);
        if (kinds)
            video_note_detection(utc_us, kinds);
        activity_note(utc_us, kinds); /* empty frames close a period */
    }

    if (sub->track == TRACK_SCENE)
        align_note_meta(g_get_monotonic_time() - mono_us);

    /* Live first, then the card, so a slow card never delays live metadata. */
    LiveFrame* f = live_frame_new(utc_us, ERS_FLAG_KEY, size);
    memcpy(f->data, payload->data, size);
    live_ring_push(track_ring(sub->track), f);
    writer_append(track_writer(sub->track), utc_us, ERS_FLAG_KEY, payload->data, size);
}

static void on_subscribed(const mdb_error_t* error, void* user_data) {
    const MetaSub* sub = user_data;
    if (error)
        syslog(LOG_WARNING, "Not recording %s: %s", sub->topic, error->message);
    else
        syslog(LOG_INFO, "Recording %s into track %s", sub->topic, track_name(sub->track));
}

void meta_start(void) {
    mdb_error_t* error = NULL;
    connection         = mdb_connection_create(on_connection_error, NULL, &error);
    if (!connection) {
        syslog(LOG_WARNING, "No message broker, metadata not recorded: %s", error ? error->message : "unknown error");
        mdb_error_destroy(&error);
        return;
    }
    for (guint i = 0; i < G_N_ELEMENTS(subs); i++) {
        MetaSub* sub = &subs[i];
        sub->config  = mdb_subscriber_config_create(sub->topic, META_SOURCE, on_message, sub, &error);
        if (!sub->config) {
            syslog(LOG_WARNING, "Cannot configure %s: %s", sub->topic, error ? error->message : "unknown error");
            mdb_error_destroy(&error);
            continue;
        }
        sub->subscriber = mdb_subscriber_create_async(connection, sub->config, on_subscribed, sub, &error);
        if (!sub->subscriber) {
            syslog(LOG_WARNING, "Cannot subscribe to %s: %s", sub->topic, error ? error->message : "unknown error");
            mdb_error_destroy(&error);
        }
    }
}

void meta_stop(void) {
    for (guint i = 0; i < G_N_ELEMENTS(subs); i++) {
        mdb_subscriber_destroy(&subs[i].subscriber);
        mdb_subscriber_config_destroy(&subs[i].config);
    }
    mdb_connection_destroy(&connection);
}
