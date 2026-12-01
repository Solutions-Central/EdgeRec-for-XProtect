/* EdgeRec Axis: records video and analytics metadata to the camera's SD card and serves it over HTTP. */
#include <axsdk/axstorage.h>
#include <glib-unix.h>
#include <glib.h>
#include <signal.h>
#include <stdlib.h>
#include <syslog.h>

#include "activity.h"
#include "api.h"
#include "common.h"
#include "config.h"
#include "meta.h"
#include "segstore.h"
#include "tracks.h"
#include "substream.h"
#include "video.h"

#define STORAGE_ID           "SD_DISK"
#define RETENTION_INTERVAL_S 15

typedef struct {
    gchar* id;
    guint subscription;
    AXStorage* storage;
    gboolean setup;
    gboolean setup_pending;
} Disk;

static GMainLoop* loop = NULL;
static Disk sd;

static gboolean on_signal(gpointer data) {
    (void)data;
    syslog(LOG_INFO, "Stopping");
    g_main_loop_quit(loop);
    return G_SOURCE_REMOVE;
}

static gboolean on_retention(gpointer data) {
    (void)data;
    segstore_enforce_retention();
    return G_SOURCE_CONTINUE;
}

static void on_released(gpointer user_data, GError* error) {
    (void)user_data;
    if (error) {
        syslog(LOG_WARNING, "Storage release failed: %s", error->message);
        g_error_free(error);
    }
}

static void storage_detach(void) {
    if (!sd.setup)
        return;
    tracks_set_storage(FALSE);
    segstore_close();
    GError* error = NULL;
    ax_storage_release_async(sd.storage, on_released, NULL, &error);
    if (error) {
        syslog(LOG_WARNING, "Storage release failed: %s", error->message);
        g_error_free(error);
    }
    sd.setup   = FALSE;
    sd.storage = NULL;
    syslog(LOG_INFO, "Stopped recording to %s", sd.id);
}

static void on_setup(AXStorage* storage, gpointer user_data, GError* error) {
    (void)user_data;
    sd.setup_pending = FALSE;
    if (!storage || error) {
        syslog(LOG_ERR, "Storage setup failed: %s", error ? error->message : "unknown error");
        if (error)
            g_error_free(error);
        return;
    }
    GError* err = NULL;
    gchar* path = ax_storage_get_path(storage, &err);
    if (!path) {
        syslog(LOG_ERR, "No storage path: %s", err ? err->message : "unknown error");
        if (err)
            g_error_free(err);
        return;
    }
    sd.storage = storage;
    sd.setup   = TRUE;
    gchar* root = g_build_filename(path, "rec", NULL);
    segstore_open(root);
    tracks_set_storage(TRUE);
    syslog(LOG_INFO, "Recording to %s", root);
    g_free(root);
    g_free(path);
}

static gboolean get_status(gchar* id, gint event, gboolean* out) {
    GError* error = NULL;
    gboolean v    = ax_storage_get_status(id, event, &error);
    if (error) {
        syslog(LOG_WARNING, "Storage status of %s unavailable: %s", id, error->message);
        g_error_free(error);
        return FALSE;
    }
    *out = v;
    return TRUE;
}

static void on_storage_event(gchar* storage_id, gpointer user_data, GError* error) {
    (void)user_data;
    if (error) {
        syslog(LOG_WARNING, "Storage event error: %s", error->message);
        g_error_free(error);
        return;
    }
    if (g_strcmp0(storage_id, sd.id) != 0)
        return;
    gboolean exiting = FALSE, available = FALSE, writable = FALSE, full = FALSE;
    if (!get_status(storage_id, AX_STORAGE_EXITING_EVENT, &exiting) ||
        !get_status(storage_id, AX_STORAGE_AVAILABLE_EVENT, &available) ||
        !get_status(storage_id, AX_STORAGE_WRITABLE_EVENT, &writable) ||
        !get_status(storage_id, AX_STORAGE_FULL_EVENT, &full))
        return;
    syslog(LOG_INFO,
           "%s: %savailable, %swritable, %sfull%s",
           storage_id,
           available ? "" : "not ",
           writable ? "" : "not ",
           full ? "" : "not ",
           exiting ? ", exiting" : "");
    if (exiting || !available) {
        storage_detach();
        return;
    }
    if (writable && !sd.setup && !sd.setup_pending) {
        GError* err      = NULL;
        sd.setup_pending = TRUE;
        ax_storage_setup_async(storage_id, on_setup, NULL, &err);
        if (err) {
            sd.setup_pending = FALSE;
            syslog(LOG_ERR, "Cannot set up %s: %s", storage_id, err->message);
            g_error_free(err);
        }
    }
}

static void storage_watch(void) {
    GError* error = NULL;
    GList* disks  = ax_storage_list(&error);
    if (error) {
        syslog(LOG_WARNING, "Cannot list storage: %s", error->message);
        g_clear_error(&error);
    }
    for (GList* n = disks; n; n = n->next) {
        gchar* id = n->data;
        if (!sd.id && g_strcmp0(id, STORAGE_ID) == 0) {
            sd.id           = g_strdup(id);
            sd.subscription = ax_storage_subscribe(sd.id, on_storage_event, NULL, &error);
            if (!sd.subscription || error) {
                syslog(LOG_ERR, "Cannot watch %s: %s", sd.id, error ? error->message : "unknown error");
                g_clear_error(&error);
            }
        }
        g_free(id);
    }
    g_list_free(disks);
    if (!sd.id)
        syslog(LOG_WARNING, "No %s present: live only, nothing is recorded", STORAGE_ID);
}

int main(void) {
    openlog("edgerec_axis", LOG_PID, LOG_USER);
    syslog(LOG_INFO, "EdgeRec Axis %s starting", EDGEREC_AXIS_VERSION);
    loop = g_main_loop_new(NULL, FALSE);
    g_unix_signal_add(SIGTERM, on_signal, NULL);
    g_unix_signal_add(SIGINT, on_signal, NULL);

    tracks_init();
    /* Stream settings as last set (from XProtect via the driver), else the defaults in config.c. */
    VideoConfig vcfg;
    config_load(&vcfg);
    if (!video_start(&vcfg, loop)) {
        tracks_free();
        return EXIT_FAILURE;
    }
    substream_start();
    meta_start();
    if (!api_start()) {
        meta_stop();
        substream_stop();
        video_stop();
        tracks_free();
        return EXIT_FAILURE;
    }
    storage_watch();
    g_timeout_add_seconds(RETENTION_INTERVAL_S, on_retention, NULL);

    g_main_loop_run(loop);

    api_stop();
    substream_stop();
    meta_stop();
    activity_flush(); /* store the period in progress while the card is still attached */
    video_stop();
    storage_detach(); /* commits open segments, then releases the card */
    if (sd.subscription)
        ax_storage_unsubscribe(sd.subscription, NULL);
    g_free(sd.id);
    tracks_free();
    g_main_loop_unref(loop);
    gboolean failed = video_failed();
    syslog(LOG_INFO, "EdgeRec Axis stopped%s", failed ? " after a capture failure" : "");
    return failed ? EXIT_FAILURE : EXIT_SUCCESS;
}
