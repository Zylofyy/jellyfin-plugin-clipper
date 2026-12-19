/*
 * Clipper for Jellyfin - web client.
 *
 * - A "Create clip" button in the video player: pick a range (starting around the current position), a title and a
 *   library, and the server cuts the clip.
 * - Chapters: named, non-overlapping regions of the timeline. The player's seek bar is carved into segments at chapter
 *   boundaries, hovering a segment shows the chapter name, and a chapter list lets you jump to, add, edit and delete them.
 * - Both editors have a preview with a scrub bar: drag through the range, or play it.
 * Everything heavy happens on the server through the /Clipper API.
 */
(function () {
    'use strict';

    if (window.__clipperLoaded) {
        return;
    }
    window.__clipperLoaded = true;

    var BUTTON_CLASS = 'btnClipper';
    var STORAGE_PREFIX = 'clipper.';
    var ZOOM_LEVELS = [20, 60, 120, 300, 600, 1800, 3600, 7200, Infinity];
    var TICK_STEPS = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];
    var CLIP_MIN_LENGTH = 0.5;
    var CHAPTER_MIN_LENGTH = 1;
    var PREVIEW_WINDOW = 60;
    var ACCENT = '#00a4dc';

    var statusCache = {};
    var activeModal = null;
    var backgroundJobs = {};

    // ------------------------------------------------------------------ helpers

    function apiClient() {
        return window.ApiClient || null;
    }

    function authHeaders() {
        var client = apiClient();
        var headers = {};
        if (!client) {
            return headers;
        }
        if (typeof client.setRequestHeaders === 'function') {
            client.setRequestHeaders(headers);
        }
        if (!headers.Authorization && typeof client.accessToken === 'function' && client.accessToken()) {
            var parts = [];
            if (client.appName) parts.push('Client="' + client.appName() + '"');
            if (client.deviceName) parts.push('Device="' + client.deviceName() + '"');
            if (client.deviceId) parts.push('DeviceId="' + client.deviceId() + '"');
            if (client.appVersion) parts.push('Version="' + client.appVersion() + '"');
            parts.push('Token="' + client.accessToken() + '"');
            headers.Authorization = 'MediaBrowser ' + parts.join(', ');
        }
        return headers;
    }

    function url(path, params) {
        return apiClient().getUrl(path, params);
    }

    /** Media URL for <img>/<video>, which cannot send headers. */
    function mediaUrl(path, params) {
        var p = Object.assign({}, params, { ApiKey: apiClient().accessToken() });
        return url(path, p);
    }

    function request(method, path, params, body) {
        var headers = authHeaders();
        headers.Accept = 'application/json';
        var init = { method: method, headers: headers };
        if (body !== undefined) {
            headers['Content-Type'] = 'application/json';
            init.body = JSON.stringify(body);
        }
        return fetch(url(path, params), init).then(function (response) {
            if (response.ok) {
                return response.status === 204 ? null : response.json();
            }
            return response.text().then(function (text) {
                var message = text;
                try {
                    var parsed = JSON.parse(text);
                    message = typeof parsed === 'string' ? parsed : (parsed.detail || parsed.title || parsed.message || text);
                } catch (e) {
                    // plain text
                }
                var error = new Error(message || ('Request failed (' + response.status + ')'));
                error.status = response.status;
                throw error;
            });
        });
    }

    function clamp(v, min, max) {
        return Math.min(Math.max(v, min), max);
    }

    function round1(v) {
        return Math.round(v * 10) / 10;
    }

    function pad(n) {
        return n < 10 ? '0' + n : String(n);
    }

    /** 3725.4 -> "1:02:05.4", 65 -> "1:05.0" */
    function formatTime(seconds, decimals) {
        if (decimals === undefined) decimals = 1;
        if (!isFinite(seconds) || seconds < 0) seconds = 0;
        var factor = Math.pow(10, decimals);
        var total = Math.round(seconds * factor) / factor;
        var h = Math.floor(total / 3600);
        var m = Math.floor((total % 3600) / 60);
        var s = total - h * 3600 - m * 60;
        var sText = decimals > 0 ? s.toFixed(decimals) : String(Math.floor(s));
        if (s < 10) sText = '0' + sText;
        return h > 0 ? h + ':' + pad(m) + ':' + sText : m + ':' + sText;
    }

    function formatDuration(seconds) {
        if (seconds < 60) return round1(seconds).toFixed(1) + 's';
        var m = Math.floor(seconds / 60);
        var s = Math.round(seconds - m * 60);
        if (s === 60) {
            m++;
            s = 0;
        }
        if (m < 60) return m + 'm ' + pad(s) + 's';
        return Math.floor(m / 60) + 'h ' + pad(m % 60) + 'm';
    }

    function formatSpan(seconds) {
        if (!isFinite(seconds)) return 'everything';
        if (seconds < 60) return seconds + ' s';
        if (seconds < 3600) return (seconds / 60) + ' min';
        return (seconds / 3600) + ' h';
    }

    /** Parses "1:02:05.4", "62:05", "125.5" into seconds; returns NaN when invalid. */
    function parseTime(text) {
        var value = String(text || '').trim().replace(',', '.');
        if (!value) return NaN;
        if (!/^\d+(:\d{1,2}){0,2}(\.\d+)?$/.test(value)) return NaN;
        var parts = value.split(':');
        var seconds = 0;
        for (var i = 0; i < parts.length; i++) {
            seconds = seconds * 60 + parseFloat(parts[i]);
        }
        return seconds;
    }

    function escapeHtml(text) {
        return String(text == null ? '' : text).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }

    function storageGet(key) {
        try {
            return window.localStorage.getItem(STORAGE_PREFIX + key);
        } catch (e) {
            return null;
        }
    }

    function storageSet(key, value) {
        try {
            window.localStorage.setItem(STORAGE_PREFIX + key, value);
        } catch (e) {
            // ignore
        }
    }

    function toast(message, isError) {
        var host = document.fullscreenElement || document.body;
        var el = document.createElement('div');
        el.className = 'clipper-toast' + (isError ? ' clipper-toast-error' : '');
        el.setAttribute('role', 'status');
        el.textContent = message;
        host.appendChild(el);
        requestAnimationFrame(function () {
            el.classList.add('clipper-toast-visible');
        });
        setTimeout(function () {
            el.classList.remove('clipper-toast-visible');
            setTimeout(function () {
                el.remove();
            }, 400);
        }, isError ? 7000 : 4500);
    }

    /** Stops the player's keyboard shortcuts and wheel-to-volume from seeing events inside our UI. */
    function isolate(el, onEscape) {
        ['keydown', 'keyup', 'keypress'].forEach(function (type) {
            el.addEventListener(type, function (e) {
                if (type === 'keydown' && e.key === 'Escape' && onEscape) {
                    e.preventDefault();
                    onEscape();
                }
                e.stopPropagation();
            });
        });
        el.addEventListener('wheel', function (e) {
            e.stopPropagation();
        });
    }

    // ------------------------------------------------------------------ frames

    /** Which tile and offset of Jellyfin's trickplay images holds the thumbnail for time t. */
    function trickplayCell(tp, t) {
        var thumb = Math.floor(Math.max(0, t) * 1000 / tp.Interval);
        if (tp.ThumbnailCount > 0) thumb = Math.min(thumb, tp.ThumbnailCount - 1);
        var perTile = tp.TileWidth * tp.TileHeight;
        var offset = thumb % perTile;
        return {
            index: Math.floor(thumb / perTile),
            x: (offset % tp.TileWidth) * tp.Width,
            y: Math.floor(offset / tp.TileWidth) * tp.Height
        };
    }

    /**
     * Paints the trickplay thumbnail for time t into el, scaled to width x height pixels.
     * @returns {boolean} false when there are no trickplay images.
     */
    function paintTrickplay(el, media, t, width, height) {
        var tp = media.Trickplay;
        if (!tp) return false;
        var cell = trickplayCell(tp, t);
        var sx = width / tp.Width;
        var sy = height / tp.Height;
        el.style.backgroundImage = 'url("' + mediaUrl('Videos/' + media.ItemId + '/Trickplay/' + tp.Width + '/' + cell.index + '.jpg', { MediaSourceId: media.MediaSourceId }) + '")';
        el.style.backgroundSize = (tp.TileWidth * tp.Width * sx) + 'px ' + (tp.TileHeight * tp.Height * sy) + 'px';
        el.style.backgroundPosition = (-cell.x * sx) + 'px ' + (-cell.y * sy) + 'px';
        return true;
    }

    function frameUrl(media, t, width) {
        return mediaUrl('Clipper/Frame', {
            itemId: media.ItemId,
            mediaSourceId: media.MediaSourceId,
            seconds: Math.max(0, t).toFixed(2),
            width: width
        });
    }

    /**
     * Loads server frames for a stream of requested times without piling up requests: only the latest request
     * waits while one is in flight.
     */
    function FrameLoader(onFrame) {
        this.onFrame = onFrame;
        this.busy = false;
        this.pending = null;
    }

    FrameLoader.prototype.load = function (src, token) {
        this.pending = { src: src, token: token };
        if (!this.busy) this.next();
    };

    FrameLoader.prototype.next = function () {
        var self = this;
        var job = this.pending;
        if (!job) return;
        this.pending = null;
        this.busy = true;
        var img = new Image();
        var done = function (ok) {
            self.busy = false;
            if (ok) self.onFrame(job.src, job.token);
            self.next();
        };
        img.onload = function () {
            done(true);
        };
        img.onerror = function () {
            done(false);
        };
        img.src = job.src;
    };

    FrameLoader.prototype.cancel = function () {
        this.pending = null;
    };

    // ------------------------------------------------------------------ styles

    function injectStyles() {
        if (document.getElementById('clipper-styles')) return;
        var css = [
            // dialogs
            '.clipper-backdrop{position:fixed;inset:0;z-index:99999;background:rgba(0,0,0,.55);display:flex;align-items:center;justify-content:center;font-family:inherit;}',
            '.clipper-dialog{--clipper-accent:' + ACCENT + ';box-sizing:border-box;width:min(780px,96vw);max-height:94vh;overflow:auto;background:#1c1c1f;color:#eee;border-radius:12px;box-shadow:0 20px 60px rgba(0,0,0,.6);padding:1.1em 1.3em 0;outline:none;font-size:15px;line-height:1.35;}',
            '.clipper-dialog *{box-sizing:border-box;}',
            '.clipper-header{display:flex;align-items:center;gap:.6em;margin-bottom:.2em;}',
            '.clipper-header h2{margin:0;font-size:1.25em;font-weight:600;flex:1;display:flex;align-items:center;gap:.4em;}',
            '.clipper-header .material-icons{font-size:1.2em;color:var(--clipper-accent);}',
            '.clipper-source{color:#aaa;font-size:.9em;margin:0 0 .8em;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}',
            '.clipper-iconbtn{background:none;border:0;color:#ccc;cursor:pointer;padding:.25em;border-radius:50%;line-height:0;}',
            '.clipper-iconbtn:hover,.clipper-iconbtn:focus-visible{background:rgba(255,255,255,.1);color:#fff;}',
            '.clipper-iconbtn .material-icons{font-size:1.3em;}',
            // scrub viewer
            '.clipper-viewer{margin-bottom:.8em;}',
            '.clipper-viewport{position:relative;background:#000;border-radius:8px 8px 0 0;overflow:hidden;aspect-ratio:16/9;max-height:min(34vh,360px);width:100%;}',
            '.clipper-vp-trick,.clipper-vp-img,.clipper-vp-video{position:absolute;left:50%;top:50%;transform:translate(-50%,-50%);}',
            '.clipper-vp-trick{background-repeat:no-repeat;}',
            '.clipper-vp-img,.clipper-vp-video{width:100%;height:100%;object-fit:contain;display:block;background:transparent;}',
            '.clipper-vp-img.hidden,.clipper-vp-video.hidden,.clipper-vp-trick.hidden{visibility:hidden;}',
            '.clipper-vp-badge{position:absolute;left:.5em;top:.5em;background:rgba(0,0,0,.7);padding:.12em .55em;border-radius:4px;font-size:.8em;font-variant-numeric:tabular-nums;pointer-events:none;}',
            '.clipper-vp-spinner{position:absolute;right:.7em;top:.6em;width:18px;height:18px;border:2px solid rgba(255,255,255,.25);border-top-color:#fff;border-radius:50%;animation:clipper-spin .8s linear infinite;display:none;}',
            '.clipper-viewer.loading .clipper-vp-spinner{display:block;}',
            '@keyframes clipper-spin{to{transform:rotate(360deg);}}',
            '.clipper-scrub{display:flex;align-items:center;gap:.55em;background:#111114;border-radius:0 0 8px 8px;padding:.35em .6em .35em .3em;}',
            '.clipper-scrub-play{background:none;border:0;color:#fff;cursor:pointer;width:2.1em;height:2.1em;border-radius:50%;display:flex;align-items:center;justify-content:center;padding:0;}',
            '.clipper-scrub-play:hover,.clipper-scrub-play:focus-visible{background:rgba(255,255,255,.12);outline:none;}',
            '.clipper-scrub-play .material-icons{font-size:1.5em;}',
            '.clipper-scrub-time{font-size:.8em;font-variant-numeric:tabular-nums;color:#ddd;white-space:nowrap;min-width:4.6em;}',
            '.clipper-scrub-len{font-size:.8em;font-variant-numeric:tabular-nums;color:#999;white-space:nowrap;}',
            '.clipper-scrub-track{position:relative;flex:1;height:22px;cursor:pointer;touch-action:none;outline:none;}',
            '.clipper-scrub-rail{position:absolute;left:0;right:0;top:50%;height:4px;margin-top:-2px;border-radius:2px;background:rgba(255,255,255,.22);overflow:hidden;transition:height .12s,margin-top .12s;}',
            '.clipper-scrub-track:hover .clipper-scrub-rail,.clipper-scrub-track.dragging .clipper-scrub-rail{height:8px;margin-top:-4px;}',
            '.clipper-scrub-buf{position:absolute;top:0;bottom:0;background:rgba(255,255,255,.32);}',
            '.clipper-scrub-fill{position:absolute;left:0;top:0;bottom:0;background:var(--clipper-accent);}',
            '.clipper-scrub-head{position:absolute;top:50%;width:14px;height:14px;margin:-7px 0 0 -7px;border-radius:50%;background:var(--clipper-accent);box-shadow:0 0 0 3px rgba(0,0,0,.25);pointer-events:none;}',
            '.clipper-scrub-track:focus-visible .clipper-scrub-head{box-shadow:0 0 0 2px #1c1c1f,0 0 0 4px #fff;}',
            '.clipper-scrub-tip{position:absolute;bottom:calc(100% + 6px);transform:translateX(-50%);background:#000;color:#fff;font-size:.72em;padding:.12em .45em;border-radius:4px;pointer-events:none;white-space:nowrap;display:none;font-variant-numeric:tabular-nums;}',
            // range editor
            '.clipper-timeline{position:relative;margin:.2em 0 .3em;padding-top:4px;user-select:none;-webkit-user-select:none;touch-action:none;}',
            '.clipper-track{position:relative;height:46px;background:#2b2b30;border-radius:6px;cursor:pointer;overflow:visible;}',
            '.clipper-ticks{position:absolute;inset:0;pointer-events:none;overflow:hidden;border-radius:6px;}',
            '.clipper-tick{position:absolute;top:0;bottom:0;width:1px;background:rgba(255,255,255,.08);}',
            '.clipper-tick.major{background:rgba(255,255,255,.18);}',
            '.clipper-ticklabels{position:relative;height:1.3em;font-size:.72em;color:#999;font-variant-numeric:tabular-nums;}',
            '.clipper-ticklabels span{position:absolute;transform:translateX(-50%);white-space:nowrap;top:.2em;}',
            '.clipper-bands{position:absolute;inset:0;pointer-events:none;overflow:hidden;border-radius:6px;}',
            '.clipper-band{position:absolute;top:0;bottom:0;border-left:1px solid rgba(255,255,255,.35);border-right:1px solid rgba(255,255,255,.35);background:rgba(255,255,255,.07);overflow:hidden;}',
            '.clipper-band span{position:absolute;left:4px;bottom:2px;right:4px;font-size:.68em;color:rgba(255,255,255,.7);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}',
            '.clipper-band.blocked{background:repeating-linear-gradient(135deg,rgba(255,255,255,.1) 0 6px,rgba(255,255,255,.03) 6px 12px);border-color:rgba(255,255,255,.25);}',
            '.clipper-range{position:absolute;top:0;bottom:0;background:rgba(0,164,220,.32);border-top:2px solid var(--clipper-accent);border-bottom:2px solid var(--clipper-accent);cursor:grab;}',
            '.clipper-range:active{cursor:grabbing;}',
            '.clipper-range.invalid{background:rgba(229,57,53,.3);border-color:#e53935;}',
            '.clipper-handle{position:absolute;top:-4px;bottom:-4px;width:14px;margin-left:-7px;background:var(--clipper-accent);border-radius:4px;cursor:ew-resize;z-index:2;outline:none;box-shadow:0 0 0 2px #1c1c1f;}',
            '.clipper-handle::after{content:"";position:absolute;left:5px;right:5px;top:30%;bottom:30%;border-left:2px solid rgba(255,255,255,.75);border-right:2px solid rgba(255,255,255,.75);}',
            '.clipper-handle:focus-visible{box-shadow:0 0 0 2px #1c1c1f,0 0 0 4px #fff;}',
            '.clipper-handle.offscreen{display:none;}',
            '.clipper-playhead{position:absolute;top:-6px;bottom:-6px;width:2px;margin-left:-1px;background:#ffb300;pointer-events:none;z-index:1;}',
            '.clipper-playhead::before{content:"";position:absolute;top:-2px;left:-5px;border:6px solid transparent;border-top-color:#ffb300;}',
            '.clipper-hover{position:absolute;bottom:calc(100% + 8px);transform:translateX(-50%);background:#000;color:#fff;font-size:.75em;padding:.15em .45em;border-radius:4px;pointer-events:none;white-space:nowrap;display:none;font-variant-numeric:tabular-nums;z-index:3;}',
            '.clipper-zoom{display:flex;align-items:center;gap:.4em;justify-content:flex-end;font-size:.8em;color:#aaa;margin-bottom:.15em;}',
            '.clipper-zoom .clipper-legend{flex:1;display:flex;gap:1em;flex-wrap:wrap;}',
            '.clipper-zoom .clipper-legend i{display:inline-block;width:.7em;height:.7em;border-radius:2px;margin-right:.3em;vertical-align:-1px;}',
            '.clipper-zoom button{background:#2b2b30;border:0;color:#ddd;width:1.9em;height:1.9em;border-radius:50%;cursor:pointer;font-size:1em;line-height:1;}',
            '.clipper-zoom button:hover{background:#3a3a40;}',
            '.clipper-zoom button:disabled{opacity:.35;cursor:default;}',
            '.clipper-times{display:grid;grid-template-columns:1fr 1fr;gap:.6em 1em;margin:.7em 0 .2em;}',
            '.clipper-time label{display:block;font-size:.8em;color:#aaa;margin-bottom:.25em;}',
            '.clipper-time-row{display:flex;gap:.25em;align-items:center;flex-wrap:wrap;}',
            '.clipper-nudge{background:#2b2b30;border:0;color:#ddd;padding:.35em .45em;border-radius:5px;cursor:pointer;font-size:.8em;font-variant-numeric:tabular-nums;}',
            '.clipper-nudge:hover{background:#3a3a40;}',
            '.clipper-nudge .material-icons{font-size:1.25em;vertical-align:middle;}',
            '.clipper-summary{display:flex;align-items:center;gap:.8em;margin:.5em 0 .9em;font-size:.9em;color:#bbb;flex-wrap:wrap;}',
            '.clipper-summary strong{color:#fff;font-variant-numeric:tabular-nums;}',
            '.clipper-summary .warn{color:#ff8a65;}',
            // form
            '.clipper-btn{background:#2b2b30;border:0;color:#eee;padding:.55em 1.1em;border-radius:6px;cursor:pointer;font-size:.95em;font-family:inherit;display:inline-flex;align-items:center;gap:.35em;}',
            '.clipper-btn:hover{background:#3a3a40;}',
            '.clipper-btn:disabled{opacity:.45;cursor:default;}',
            '.clipper-btn.primary{background:var(--clipper-accent);color:#fff;font-weight:600;}',
            '.clipper-btn.primary:hover{filter:brightness(1.1);}',
            '.clipper-btn.danger{color:#ff8a80;}',
            '.clipper-btn .material-icons{font-size:1.15em;}',
            '.clipper-fields{display:grid;grid-template-columns:1fr 1fr;gap:.8em 1em;}',
            '.clipper-field.wide{grid-column:1/-1;}',
            '.clipper-field label{display:block;font-size:.8em;color:#aaa;margin-bottom:.3em;}',
            '.clipper-dialog input[type=text],.clipper-dialog select{width:100%;background:#2b2b30;color:#eee;border:1px solid #3a3a40;border-radius:6px;padding:.55em .6em;font-size:.95em;font-family:inherit;}',
            '.clipper-dialog .clipper-time-row input[type=text]{width:7.2em;font-variant-numeric:tabular-nums;text-align:center;}',
            '.clipper-dialog input[type=text]:focus,.clipper-dialog select:focus{outline:none;border-color:var(--clipper-accent);}',
            '.clipper-dialog input.invalid{border-color:#e53935;}',
            '.clipper-hint{font-size:.75em;color:#888;margin-top:.3em;word-break:break-all;}',
            '.clipper-error{display:none;background:rgba(229,57,53,.15);border:1px solid rgba(229,57,53,.5);color:#ffb4ab;border-radius:6px;padding:.5em .7em;margin-top:.9em;font-size:.9em;}',
            '.clipper-error.visible{display:block;}',
            '.clipper-footer{display:flex;justify-content:flex-end;gap:.6em;margin-top:.6em;align-items:center;position:sticky;bottom:0;z-index:4;background:#1c1c1f;padding:.7em 0 1em;}',
            '.clipper-footer .spacer{flex:1;}',
            '.clipper-progress{flex:1;display:none;align-items:center;gap:.7em;font-size:.9em;color:#ccc;min-width:0;}',
            '.clipper-progress.visible{display:flex;}',
            '.clipper-bar{flex:1;height:6px;background:#2b2b30;border-radius:3px;overflow:hidden;min-width:60px;}',
            '.clipper-bar div{height:100%;width:0;background:var(--clipper-accent);transition:width .4s;}',
            '.clipper-progress .text{white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}',
            '.clipper-done{color:#81c784;}',
            '.clipper-loading{padding:2.5em 0;text-align:center;color:#aaa;}',
            '.clipper-toast{position:fixed;left:50%;bottom:6em;transform:translate(-50%,20px);background:#2b2b30;color:#fff;padding:.7em 1.1em;border-radius:8px;box-shadow:0 8px 30px rgba(0,0,0,.5);z-index:100000;opacity:0;transition:opacity .3s,transform .3s;max-width:90vw;font-size:.95em;}',
            '.clipper-toast-visible{opacity:1;transform:translate(-50%,0);}',
            '.clipper-toast-error{background:#b71c1c;}',
            // carved player timeline
            '.clipper-slider-host{position:relative;}',
            '.clipper-segbar{position:absolute;left:0;right:0;top:50%;height:20px;margin-top:-10px;padding:0 .54em;box-sizing:border-box;pointer-events:none;display:none;z-index:0;}',
            '.clipper-carved .clipper-segbar{display:block;}',
            '.clipper-carved .mdl-slider-background-flex,.clipper-carved .sliderMarkerContainer,.clipper-carved .sliderBubble{opacity:0 !important;}',
            '.clipper-segbar-inner{position:relative;width:100%;height:100%;}',
            '.clipper-seg{position:absolute;top:50%;height:4px;margin-top:-2px;min-width:6px;border-radius:2px;background:rgba(255,255,255,.3);overflow:hidden;transition:height .12s ease,margin-top .12s ease;}',
            '.clipper-seg.gap{background:rgba(255,255,255,.13);}',
            '.clipper-seg.hover{height:8px;margin-top:-4px;}',
            '.clipper-seg .buf{position:absolute;left:0;top:0;bottom:0;background:rgba(255,255,255,.4);}',
            '.clipper-seg .fill{position:absolute;left:0;top:0;bottom:0;background:' + ACCENT + ';}',
            '.clipper-seg.gap .fill{opacity:.65;}',
            '.clipper-chpop{position:absolute;bottom:calc(100% + 6px);transform:translateX(-50%);display:none;flex-direction:column;align-items:center;gap:6px;pointer-events:none;z-index:5;}',
            '.clipper-chpop.visible{display:flex;}',
            '.clipper-chpop-thumb{width:176px;height:99px;box-sizing:border-box;border-radius:8px;border:2px solid #fff;background:#000 no-repeat;background-size:cover;box-shadow:0 8px 24px rgba(0,0,0,.5);display:none;}',
            '.clipper-chpop-thumb.visible{display:block;}',
            '.clipper-chpop-title{padding:5px 10px;border-radius:6px;background:rgba(14,14,17,.92);font-size:13px;font-weight:600;white-space:nowrap;max-width:320px;overflow:hidden;text-overflow:ellipsis;color:#fff;}',
            '.clipper-chpop-title:empty{display:none;}',
            '.clipper-chpop-time{font-size:12px;font-weight:600;color:#f4f4f5;font-variant-numeric:tabular-nums;text-shadow:0 1px 3px rgba(0,0,0,.9);}',
            // chapter chip in the player controls
            '.clipper-chip{display:inline-flex;align-items:center;gap:.45em;height:2.2em;max-width:22em;min-width:0;padding:0 .5em 0 .8em;margin:0 .4em;border:0;border-radius:1.1em;background:rgba(255,255,255,.12);color:#fff;font-size:.9em;font-family:inherit;cursor:pointer;white-space:nowrap;}',
            '.clipper-chip:hover,.clipper-chip:focus-visible{background:rgba(255,255,255,.2);outline:none;}',
            '.clipper-chip .n{color:#c4c4cc;}',
            '.clipper-chip .t{overflow:hidden;text-overflow:ellipsis;}',
            '.clipper-chip .material-icons{font-size:1.15em;}',
            '.clipper-chip.hide{display:none;}',
            // chapter list panel
            '.clipper-chpanel{--clipper-accent:' + ACCENT + ';position:fixed;top:12px;right:12px;bottom:9.5em;width:360px;max-width:calc(100vw - 24px);background:rgba(18,18,22,.97);border-radius:12px;display:flex;flex-direction:column;overflow:hidden;box-shadow:0 16px 48px rgba(0,0,0,.5);z-index:99990;color:#f4f4f5;font-size:14px;}',
            '.clipper-chpanel *{box-sizing:border-box;}',
            '.clipper-chpanel-head{display:flex;align-items:center;gap:.4em;padding:6px 6px 6px 16px;}',
            '.clipper-chpanel-head .title{font-size:15px;font-weight:600;}',
            '.clipper-chpanel-head .count{font-size:13px;color:#a1a1aa;flex:1;}',
            '.clipper-chpanel-list{flex:1;overflow-y:auto;padding:0 8px 8px;display:flex;flex-direction:column;gap:2px;scrollbar-width:thin;scrollbar-color:#3f3f46 transparent;}',
            '.clipper-chrow{position:relative;display:flex;align-items:center;gap:12px;width:100%;padding:8px;border:0;border-radius:8px;background:transparent;color:#f4f4f5;text-align:left;cursor:pointer;font-family:inherit;}',
            '.clipper-chrow:hover,.clipper-chrow:focus-within{background:rgba(255,255,255,.07);}',
            '.clipper-chrow.cur{background:rgba(255,255,255,.12);}',
            '.clipper-chthumb{position:relative;flex:none;width:96px;height:54px;border-radius:6px;overflow:hidden;background:#2e3b4a no-repeat;background-size:cover;display:flex;align-items:center;justify-content:center;}',
            '.clipper-chthumb .num{font-size:18px;font-weight:700;color:rgba(255,255,255,.5);}',
            '.clipper-chthumb.has-img .num{display:none;}',
            '.clipper-chthumb .time{position:absolute;right:4px;bottom:4px;padding:1px 5px;border-radius:4px;background:rgba(0,0,0,.72);font-size:11px;font-weight:600;font-variant-numeric:tabular-nums;}',
            '.clipper-chthumb .prog{position:absolute;left:0;bottom:0;height:3px;background:var(--clipper-accent);}',
            '.clipper-chtext{display:flex;flex-direction:column;gap:3px;min-width:0;flex:1;}',
            '.clipper-chtext .name{font-size:14px;font-weight:600;line-height:1.3;overflow:hidden;text-overflow:ellipsis;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;}',
            '.clipper-chtext .meta{font-size:12px;color:#a1a1aa;font-variant-numeric:tabular-nums;}',
            '.clipper-chtext .now{font-size:12px;font-weight:600;color:var(--clipper-accent);}',
            '.clipper-chactions{display:flex;flex-direction:column;gap:0;opacity:0;transition:opacity .12s;}',
            '.clipper-chrow:hover .clipper-chactions,.clipper-chrow:focus-within .clipper-chactions,.clipper-chpanel.touch .clipper-chactions{opacity:1;}',
            '.clipper-chactions button{background:none;border:0;color:#ccc;cursor:pointer;width:28px;height:26px;border-radius:6px;display:flex;align-items:center;justify-content:center;padding:0;}',
            '.clipper-chactions button:hover,.clipper-chactions button:focus-visible{background:rgba(255,255,255,.14);color:#fff;outline:none;}',
            '.clipper-chactions .material-icons{font-size:18px;}',
            '.clipper-chconfirm{position:absolute;inset:0;border-radius:8px;background:#2a1517;display:flex;align-items:center;justify-content:flex-end;gap:.5em;padding:0 .7em;}',
            '.clipper-chconfirm span{flex:1;font-size:13px;}',
            '.clipper-chempty{color:#a1a1aa;padding:1.5em 1em;text-align:center;line-height:1.5;}',
            '.clipper-chpanel .clipper-btn{font-size:13px;padding:.45em .8em;}',
            '@media (max-width:600px){.clipper-dialog{padding:.9em .9em 0;font-size:14px;}.clipper-fields,.clipper-times{grid-template-columns:1fr;}.clipper-nudge.fine{display:none;}.clipper-chip .t{display:none;}.clipper-chpanel{width:auto;left:12px;}}'
        ].join('\n');
        var style = document.createElement('style');
        style.id = 'clipper-styles';
        style.textContent = css;
        document.head.appendChild(style);
    }

    // ------------------------------------------------------------------ player integration

    function getOsdPage() {
        var pages = document.querySelectorAll('#videoOsdPage');
        for (var i = pages.length - 1; i >= 0; i--) {
            if (!pages[i].classList.contains('hide')) return pages[i];
        }
        return pages.length ? pages[pages.length - 1] : null;
    }

    function playerVideo() {
        return document.querySelector('video.htmlvideoplayer') || document.querySelector('video:not(.clipper-vp-video)');
    }

    /** Current playback position in seconds, read from the player UI. */
    function readPlayerPosition() {
        var page = getOsdPage();
        var shown = NaN;
        if (page) {
            var text = page.querySelector('.osdPositionText');
            if (text) shown = parseTime(text.textContent);
        }

        // The <video> element has sub-second precision but can be offset while transcoding;
        // trust it only when it agrees with what the OSD displays.
        var video = playerVideo();
        if (video && isFinite(video.currentTime) && video.currentTime > 0) {
            if (isNaN(shown) || Math.abs(video.currentTime - shown) < 2) {
                return video.currentTime;
            }
        }
        if (isNaN(shown) && player.data && player.slider) {
            return parseFloat(player.slider.value) / 100 * player.data.DurationSeconds;
        }
        return shown;
    }

    function isPlaying() {
        var page = getOsdPage();
        var icon = page && page.querySelector('.btnPause .material-icons');
        if (icon) return icon.classList.contains('pause');
        var video = playerVideo();
        return !!(video && !video.paused);
    }

    function togglePlayback() {
        var page = getOsdPage();
        var btn = page && page.querySelector('.btnPause');
        if (btn) {
            btn.click();
            return;
        }
        var video = playerVideo();
        if (video) {
            if (video.paused) video.play();
            else video.pause();
        }
    }

    /** Seeks the Jellyfin player: its position slider seeks on "change". */
    function seekPlayer(seconds) {
        if (!player.slider || !player.data || !(player.data.DurationSeconds > 0)) return;
        player.slider.value = clamp(seconds / player.data.DurationSeconds * 100, 0, 100);
        player.slider.dispatchEvent(new Event('change', { bubbles: true }));
        updatePlayerProgress();
    }

    function getStatus() {
        var client = apiClient();
        if (!client || !client.accessToken || !client.accessToken()) {
            return Promise.resolve({ CanClip: false });
        }
        var key = (client.getCurrentUserId && client.getCurrentUserId()) || client.accessToken();
        if (!statusCache[key]) {
            statusCache[key] = request('GET', 'Clipper/Status').catch(function () {
                delete statusCache[key];
                return { CanClip: false };
            });
        }
        return statusCache[key];
    }

    function createButton() {
        var button = document.createElement('button');
        button.setAttribute('is', 'paper-icon-button-light');
        button.type = 'button';
        button.className = BUTTON_CLASS + ' autoSize paper-icon-button-light hide';
        button.title = 'Create clip';
        button.setAttribute('aria-label', 'Create clip');
        button.innerHTML = '<span class="xlargePaperIconButton material-icons content_cut" aria-hidden="true"></span>';
        button.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            openClipDialog();
        });
        return button;
    }

    function ensureButton() {
        var containers = document.querySelectorAll('#videoOsdPage .videoOsdBottom .buttons');
        for (var i = 0; i < containers.length; i++) {
            var container = containers[i];
            if (container.querySelector('.' + BUTTON_CLASS)) continue;

            var button = createButton();
            var anchor = container.querySelector('.btnVideoOsdSettings') || container.querySelector('.btnAirPlay') || container.querySelector('.btnFullscreen');
            if (anchor && anchor.parentNode) {
                anchor.parentNode.insertBefore(button, anchor);
            } else {
                container.appendChild(button);
            }

            (function (btn) {
                getStatus().then(function (status) {
                    btn.classList.toggle('hide', !status.CanClip);
                });
            })(button);
        }
    }

    // ------------------------------------------------------------------ modal shell

    /**
     * A dialog over the player. Pauses playback while open (resuming on close) and keeps the player's keyboard
     * shortcuts away from it.
     */
    function Modal(opts) {
        var self = this;
        if (activeModal) activeModal.close();
        injectStyles();
        activeModal = this;

        this.opts = opts;
        this.closed = false;
        this.wasPlaying = isPlaying();
        if (this.wasPlaying) togglePlayback();

        var host = document.fullscreenElement || document.body;
        this.backdrop = document.createElement('div');
        this.backdrop.className = 'clipper-backdrop';
        this.backdrop.innerHTML =
            '<div class="clipper-dialog" role="dialog" aria-modal="true" aria-labelledby="clipperTitle" tabindex="-1">' +
            '<div class="clipper-header"><h2 id="clipperTitle"><span class="material-icons ' + opts.icon + '" aria-hidden="true"></span>' + escapeHtml(opts.title) + '</h2>' +
            '<button type="button" class="clipper-iconbtn" data-action="close" title="Close" aria-label="Close"><span class="material-icons close" aria-hidden="true"></span></button></div>' +
            '<div class="clipper-body"><div class="clipper-loading">Loading…</div></div>' +
            '</div>';
        host.appendChild(this.backdrop);
        this.dialog = this.backdrop.querySelector('.clipper-dialog');
        this.body = this.backdrop.querySelector('.clipper-body');

        isolate(this.backdrop, function () {
            self.close();
        });
        this.backdrop.addEventListener('click', function (e) {
            e.stopPropagation();
            var action = e.target.closest && e.target.closest('[data-action]');
            if (!action) return;
            var name = action.getAttribute('data-action');
            if (name === 'close') self.close();
            else if (opts.onAction) opts.onAction(name, action);
        });

        this.onLocationChange = function () {
            if (window.location.hash.indexOf('/video') === -1) self.close();
        };
        window.addEventListener('hashchange', this.onLocationChange);
        window.addEventListener('popstate', this.onLocationChange);
        this.dialog.focus();
    }

    Modal.prototype.setTitle = function (title) {
        var h = this.dialog.querySelector('#clipperTitle');
        h.lastChild.textContent = title;
    };

    Modal.prototype.close = function () {
        if (this.closed) return;
        this.closed = true;
        if (this.opts.onClose) this.opts.onClose();
        window.removeEventListener('hashchange', this.onLocationChange);
        window.removeEventListener('popstate', this.onLocationChange);
        this.backdrop.remove();
        if (activeModal === this) activeModal = null;
        if (this.wasPlaying && getOsdPage() && !isPlaying()) togglePlayback();
    };

    // ------------------------------------------------------------------ range editor

    /**
     * A zoomable timeline with two handles for picking a range, time inputs with nudge buttons, other regions drawn
     * as bands, and a length summary.
     *
     * opts: duration, playhead, start, end, minLength, maxLength, bands [{StartSeconds, EndSeconds, Name}],
     *       blocked (bands cannot be entered), labels {start, end}, validate(start, end) -> message,
     *       onChange(which, final) where which is 'start', 'end' or 'range'.
     */
    function RangeEditor(opts) {
        this.opts = opts;
        this.duration = opts.duration;
        this.playhead = opts.playhead;
        this.minLength = opts.minLength;
        this.maxLength = opts.maxLength || Infinity;
        this.start = round1(opts.start);
        this.end = round1(opts.end);
        this.error = '';
        this.disabled = false;

        var zoom = 0;
        var wanted = Math.max(120, (this.end - this.start) * 3);
        while (zoom < ZOOM_LEVELS.length - 1 && ZOOM_LEVELS[zoom] < wanted) zoom++;
        this.zoomIndex = zoom;
        this.centerView((this.start + this.end) / 2);

        var labels = opts.labels || {};
        var legend = '<span><i style="background:#ffb300"></i>Where you were</span><span><i style="background:' + ACCENT + '"></i>' + escapeHtml(labels.selection || 'Selection') + '</span>';
        if (opts.bands && opts.bands.length) {
            legend += '<span><i style="background:' + (opts.blocked ? 'repeating-linear-gradient(135deg,#888 0 2px,#444 2px 4px)' : 'rgba(255,255,255,.35)') + '"></i>' + (opts.blocked ? 'Other chapters' : 'Chapters') + '</span>';
        }

        this.el = document.createElement('div');
        this.el.className = 'clipper-range-editor';
        this.el.innerHTML =
            '<div class="clipper-zoom">' +
            '  <span class="clipper-legend">' + legend + '</span>' +
            '  <span class="clipper-zoomlabel"></span>' +
            '  <button type="button" data-re="zoomout" title="Zoom out" aria-label="Zoom out">−</button>' +
            '  <button type="button" data-re="zoomin" title="Zoom in" aria-label="Zoom in">+</button>' +
            '</div>' +
            '<div class="clipper-timeline">' +
            '  <div class="clipper-track">' +
            '    <div class="clipper-ticks"></div>' +
            '    <div class="clipper-bands"></div>' +
            '    <div class="clipper-range"></div>' +
            '    <div class="clipper-playhead"></div>' +
            '    <div class="clipper-handle" data-handle="start" tabindex="0" role="slider" aria-label="' + escapeHtml(labels.start || 'Start') + '"></div>' +
            '    <div class="clipper-handle" data-handle="end" tabindex="0" role="slider" aria-label="' + escapeHtml(labels.end || 'End') + '"></div>' +
            '    <div class="clipper-hover"></div>' +
            '  </div>' +
            '  <div class="clipper-ticklabels"></div>' +
            '</div>' +
            '<div class="clipper-times">' +
            timeEditor('start', labels.start || 'Start') +
            timeEditor('end', labels.end || 'End') +
            '</div>' +
            '<div class="clipper-summary">Length <strong class="clipper-length"></strong><span class="clipper-lengthwarn warn"></span></div>';

        var q = this.el.querySelector.bind(this.el);
        this.el_ = {
            track: q('.clipper-track'),
            ticks: q('.clipper-ticks'),
            tickLabels: q('.clipper-ticklabels'),
            bands: q('.clipper-bands'),
            range: q('.clipper-range'),
            playheadMarker: q('.clipper-playhead'),
            handleStart: q('[data-handle=start]'),
            handleEnd: q('[data-handle=end]'),
            hover: q('.clipper-hover'),
            zoomLabel: q('.clipper-zoomlabel'),
            zoomIn: q('[data-re=zoomin]'),
            zoomOut: q('[data-re=zoomout]'),
            startInput: q('[data-time=start]'),
            endInput: q('[data-time=end]'),
            length: q('.clipper-length'),
            warn: q('.clipper-lengthwarn')
        };
        this.summary = q('.clipper-summary');

        this.bindTimeline();
        this.bindInputs();
        this.bindButtons();
    }

    function timeEditor(which, label) {
        var id = 'clipper-' + which + '-' + Math.random().toString(36).slice(2, 8);
        return '<div class="clipper-time"><label for="' + id + '">' + escapeHtml(label) + '</label><div class="clipper-time-row">' +
            '<button type="button" class="clipper-nudge" data-re="nudge" data-which="' + which + '" data-delta="-1" title="1 second earlier">−1s</button>' +
            '<button type="button" class="clipper-nudge fine" data-re="nudge" data-which="' + which + '" data-delta="-0.1" title="0.1 second earlier">−.1</button>' +
            '<input type="text" id="' + id + '" data-time="' + which + '" inputmode="decimal" spellcheck="false" autocomplete="off">' +
            '<button type="button" class="clipper-nudge fine" data-re="nudge" data-which="' + which + '" data-delta="0.1" title="0.1 second later">+.1</button>' +
            '<button type="button" class="clipper-nudge" data-re="nudge" data-which="' + which + '" data-delta="1" title="1 second later">+1s</button>' +
            '<button type="button" class="clipper-nudge" data-re="toplayhead" data-which="' + which + '" title="Set to where you were watching"><span class="material-icons my_location" aria-hidden="true"></span></button>' +
            '</div></div>';
    }

    RangeEditor.prototype.viewLength = function () {
        return Math.min(ZOOM_LEVELS[this.zoomIndex], this.duration);
    };

    RangeEditor.prototype.centerView = function (center) {
        var len = this.viewLength();
        this.viewStart = clamp(center - len / 2, 0, Math.max(0, this.duration - len));
        this.viewEnd = this.viewStart + len;
    };

    /** Keeps the selection visible after it was changed from outside the timeline. */
    RangeEditor.prototype.revealSelection = function () {
        if (this.end - this.start > this.viewLength()) {
            while (this.zoomIndex < ZOOM_LEVELS.length - 1 && this.viewLength() < (this.end - this.start) * 1.2) this.zoomIndex++;
            this.centerView((this.start + this.end) / 2);
        } else if (this.start < this.viewStart || this.end > this.viewEnd) {
            this.centerView((this.start + this.end) / 2);
        }
    };

    RangeEditor.prototype.pct = function (t) {
        return ((t - this.viewStart) / (this.viewEnd - this.viewStart)) * 100;
    };

    RangeEditor.prototype.timeAt = function (clientX) {
        var rect = this.el_.track.getBoundingClientRect();
        var ratio = clamp((clientX - rect.left) / rect.width, 0, 1);
        return round1(this.viewStart + ratio * (this.viewEnd - this.viewStart));
    };

    /** The free stretch around the current selection when other chapters cannot be entered. */
    RangeEditor.prototype.freeBounds = function () {
        var lo = 0;
        var hi = this.duration;
        var s = this.start;
        var e = this.end;
        var bands = this.opts.blocked ? this.opts.bands || [] : [];
        for (var i = 0; i < bands.length; i++) {
            var b = bands[i];
            if (b.StartSeconds < e - 0.001 && s < b.EndSeconds - 0.001) {
                return null; // the selection already overlaps something (typed in); do not clamp
            }
            if (b.EndSeconds <= s + 0.001) lo = Math.max(lo, b.EndSeconds);
            if (b.StartSeconds >= e - 0.001) hi = Math.min(hi, b.StartSeconds);
        }
        return { lo: lo, hi: hi };
    };

    /** Applies a dragged/nudged change, kept inside the free stretch and at least minLength long. */
    RangeEditor.prototype.setRange = function (start, end, which) {
        var bounds = this.freeBounds() || { lo: 0, hi: this.duration };
        var min = this.minLength;
        if (which === 'range') {
            var len = end - start;
            start = clamp(start, bounds.lo, Math.max(bounds.lo, bounds.hi - len));
            end = start + len;
        } else if (which === 'start') {
            start = clamp(start, bounds.lo, end - min);
        } else if (which === 'end') {
            end = clamp(end, start + min, bounds.hi);
        }
        start = clamp(start, 0, this.duration);
        end = clamp(end, 0, this.duration);
        if (end - start < min) {
            if (which === 'start') start = Math.max(0, end - min);
            else end = Math.min(this.duration, start + min);
        }
        this.start = round1(start);
        this.end = round1(end);
    };

    RangeEditor.prototype.moveEdge = function (which, t, final) {
        if (which === 'start') this.setRange(t, this.end, 'start');
        else this.setRange(this.start, t, 'end');
        this.update();
        this.changed(which, final);
    };

    RangeEditor.prototype.changed = function (which, final) {
        if (this.opts.onChange) this.opts.onChange(which, !!final);
    };

    RangeEditor.prototype.update = function () {
        var el = this.el_;
        var startPct = this.pct(this.start);
        var endPct = this.pct(this.end);
        var visStart = clamp(startPct, 0, 100);
        var visEnd = clamp(endPct, 0, 100);

        el.range.style.left = visStart + '%';
        el.range.style.width = Math.max(0, visEnd - visStart) + '%';
        el.range.style.display = visEnd <= 0 || visStart >= 100 ? 'none' : '';
        el.handleStart.style.left = startPct + '%';
        el.handleEnd.style.left = endPct + '%';
        el.handleStart.classList.toggle('offscreen', startPct < 0 || startPct > 100);
        el.handleEnd.classList.toggle('offscreen', endPct < 0 || endPct > 100);
        el.handleStart.setAttribute('aria-valuetext', formatTime(this.start));
        el.handleEnd.setAttribute('aria-valuetext', formatTime(this.end));

        var hasPlayhead = isFinite(this.playhead);
        var phPct = hasPlayhead ? this.pct(this.playhead) : -1;
        el.playheadMarker.style.left = phPct + '%';
        el.playheadMarker.style.display = !hasPlayhead || phPct < 0 || phPct > 100 ? 'none' : '';

        if (document.activeElement !== el.startInput) el.startInput.value = formatTime(this.start);
        if (document.activeElement !== el.endInput) el.endInput.value = formatTime(this.end);

        var length = this.end - this.start;
        el.length.textContent = formatDuration(length);
        this.error = '';
        if (length > this.maxLength + 0.01) this.error = 'Maximum is ' + formatDuration(this.maxLength);
        if (!this.error && this.opts.validate) this.error = this.opts.validate(this.start, this.end) || '';
        el.warn.textContent = this.error;
        el.range.classList.toggle('invalid', !!this.error);
        el.startInput.classList.toggle('invalid', !!this.error && this.errorEdge === 'start');
        el.endInput.classList.toggle('invalid', !!this.error && this.errorEdge === 'end');

        el.zoomLabel.textContent = 'Showing ' + formatSpan(this.viewLength() >= this.duration ? Infinity : ZOOM_LEVELS[this.zoomIndex]);
        el.zoomIn.disabled = this.disabled || this.zoomIndex === 0;
        el.zoomOut.disabled = this.disabled || this.viewLength() >= this.duration;

        this.renderTicks();
        this.renderBands();
    };

    RangeEditor.prototype.renderTicks = function () {
        var span = this.viewEnd - this.viewStart;
        var width = this.el_.track.clientWidth || 600;
        var maxLabels = Math.max(2, Math.floor(width / 70));
        var step = TICK_STEPS[TICK_STEPS.length - 1];
        for (var i = 0; i < TICK_STEPS.length; i++) {
            if (span / TICK_STEPS[i] <= maxLabels) {
                step = TICK_STEPS[i];
                break;
            }
        }
        var minor = step / (step >= 60 ? 4 : 5);
        var ticks = '';
        var labels = '';
        var first = Math.ceil(this.viewStart / minor) * minor;
        for (var t = first; t <= this.viewEnd + 1e-6; t += minor) {
            var isMajor = Math.abs(t / step - Math.round(t / step)) < 1e-6;
            var p = this.pct(t);
            ticks += '<div class="clipper-tick' + (isMajor ? ' major' : '') + '" style="left:' + p + '%"></div>';
            if (isMajor && p > 3 && p < 97) {
                labels += '<span style="left:' + p + '%">' + formatTime(t, 0) + '</span>';
            }
        }
        this.el_.ticks.innerHTML = ticks;
        this.el_.tickLabels.innerHTML = labels;
    };

    RangeEditor.prototype.renderBands = function () {
        var html = '';
        var bands = this.opts.bands || [];
        for (var i = 0; i < bands.length; i++) {
            var b = bands[i];
            var l = clamp(this.pct(b.StartSeconds), 0, 100);
            var r = clamp(this.pct(b.EndSeconds), 0, 100);
            if (r <= 0 || l >= 100 || r - l <= 0) continue;
            html += '<div class="clipper-band' + (this.opts.blocked ? ' blocked' : '') + '" style="left:' + l + '%;width:' + (r - l) + '%" title="' + escapeHtml(b.Name) + '"><span>' + escapeHtml(b.Name) + '</span></div>';
        }
        this.el_.bands.innerHTML = html;
    };

    RangeEditor.prototype.bindTimeline = function () {
        var self = this;
        var el = this.el_;
        var drag = null;

        el.track.addEventListener('pointerdown', function (e) {
            if (e.button !== 0 || self.disabled) return;
            e.preventDefault();
            var t = self.timeAt(e.clientX);
            var handle = e.target.getAttribute && e.target.getAttribute('data-handle');
            if (handle) {
                drag = { mode: handle };
            } else if (e.target === el.range) {
                drag = { mode: 'range', offset: t - self.start, length: self.end - self.start };
            } else {
                // Click on the empty track: move the closest edge there.
                var mode = Math.abs(t - self.start) <= Math.abs(t - self.end) ? 'start' : 'end';
                drag = { mode: mode };
                self.moveEdge(mode, t, false);
            }
            el.track.setPointerCapture(e.pointerId);
            (drag.mode === 'end' ? el.handleEnd : el.handleStart).focus({ preventScroll: true });
        });

        el.track.addEventListener('pointermove', function (e) {
            var t = self.timeAt(e.clientX);
            el.hover.style.display = 'block';
            el.hover.style.left = clamp(self.pct(t), 0, 100) + '%';
            var band = (self.opts.bands || []).filter(function (b) {
                return t >= b.StartSeconds && t < b.EndSeconds;
            })[0];
            el.hover.textContent = formatTime(t) + (band ? ' · ' + band.Name : '');
            if (!drag) return;
            if (drag.mode === 'range') {
                var start = clamp(t - drag.offset, 0, self.duration - drag.length);
                self.setRange(start, start + drag.length, 'range');
                self.update();
                self.changed('range', false);
            } else {
                self.moveEdge(drag.mode, t, false);
            }
        });

        var endDrag = function () {
            if (drag) {
                var mode = drag.mode;
                drag = null;
                self.changed(mode, true);
            }
        };
        el.track.addEventListener('pointerup', endDrag);
        el.track.addEventListener('pointercancel', endDrag);
        el.track.addEventListener('pointerleave', function () {
            el.hover.style.display = 'none';
        });

        [el.handleStart, el.handleEnd].forEach(function (handle) {
            handle.addEventListener('keydown', function (e) {
                if (self.disabled) return;
                var which = handle.getAttribute('data-handle');
                var step = e.shiftKey ? 1 : 0.1;
                var delta = 0;
                if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') delta = -step;
                else if (e.key === 'ArrowRight' || e.key === 'ArrowUp') delta = step;
                else if (e.key === 'PageDown') delta = -10;
                else if (e.key === 'PageUp') delta = 10;
                if (!delta) return;
                e.preventDefault();
                self.moveEdge(which, (which === 'start' ? self.start : self.end) + delta, true);
                self.revealSelection();
                self.update();
            });
        });
    };

    /**
     * Typed times move freely (even into another chapter, so a chapter can be moved to a different gap); an edge typed
     * past the other one moves the whole range. Problems show up as an error until fixed.
     */
    RangeEditor.prototype.bindInputs = function () {
        var self = this;
        [['start', this.el_.startInput], ['end', this.el_.endInput]].forEach(function (pair) {
            var which = pair[0];
            var input = pair[1];
            var commit = function () {
                var t = parseTime(input.value);
                if (isNaN(t) || t > self.duration) {
                    input.classList.add('invalid');
                    return false;
                }
                var len = self.end - self.start;
                var s = self.start;
                var e = self.end;
                if (which === 'start') {
                    s = t;
                    if (e - s < self.minLength) e = Math.min(self.duration, s + len);
                } else {
                    e = t;
                    if (e - s < self.minLength) s = Math.max(0, e - len);
                }
                if (e - s < self.minLength) {
                    input.classList.add('invalid');
                    return false;
                }
                self.start = round1(s);
                self.end = round1(e);
                self.errorEdge = which;
                self.revealSelection();
                self.update();
                self.changed(which, true);
                return true;
            };
            input.addEventListener('change', commit);
            input.addEventListener('keydown', function (e) {
                if (e.key === 'Enter') {
                    e.preventDefault();
                    if (commit()) input.select();
                }
            });
            input.addEventListener('blur', function () {
                input.value = formatTime(which === 'start' ? self.start : self.end);
            });
        });
    };

    RangeEditor.prototype.bindButtons = function () {
        var self = this;
        this.el.addEventListener('click', function (e) {
            var btn = e.target.closest && e.target.closest('[data-re]');
            if (!btn || self.disabled) return;
            var action = btn.getAttribute('data-re');
            var which = btn.getAttribute('data-which');
            if (action === 'zoomin' && self.zoomIndex > 0) {
                self.zoomIndex--;
                self.centerView((self.start + self.end) / 2);
                self.update();
            } else if (action === 'zoomout' && self.viewLength() < self.duration) {
                self.zoomIndex++;
                self.centerView((self.start + self.end) / 2);
                self.update();
            } else if (action === 'nudge') {
                self.moveEdge(which, (which === 'start' ? self.start : self.end) + parseFloat(btn.getAttribute('data-delta')), true);
                self.revealSelection();
                self.update();
            } else if (action === 'toplayhead' && isFinite(self.playhead)) {
                var len = self.end - self.start;
                if (which === 'start' && self.playhead >= self.end) {
                    self.setRange(self.playhead, self.playhead + len, 'range');
                } else if (which === 'end' && self.playhead <= self.start) {
                    self.setRange(self.playhead - len, self.playhead, 'range');
                } else {
                    self.setRange(which === 'start' ? self.playhead : self.start, which === 'end' ? self.playhead : self.end, which);
                }
                self.revealSelection();
                self.update();
                self.changed(which, true);
            }
        });
    };

    RangeEditor.prototype.setDisabled = function (disabled) {
        this.disabled = disabled;
        var controls = this.el.querySelectorAll('input, button');
        for (var i = 0; i < controls.length; i++) controls[i].disabled = disabled;
        this.el_.track.style.pointerEvents = disabled ? 'none' : '';
        this.el_.track.style.opacity = disabled ? '.6' : '';
    };

    // ------------------------------------------------------------------ scrub viewer

    /**
     * Preview of a range: a viewport plus a scrub bar spanning the range. Dragging shows frames (Jellyfin's trickplay
     * thumbnails instantly when they exist, then a sharp frame from the server); Play streams a seekable preview in
     * 60 second windows, and scrubbing while playing seeks it.
     *
     * media: { ItemId, MediaSourceId, Trickplay }; opts: { audio: () => index or null }
     */
    function ScrubViewer(media, opts) {
        var self = this;
        this.media = media;
        this.opts = opts || {};
        this.start = 0;
        this.end = 1;
        this.t = 0;
        this.win = null;
        this.playing = false;
        this.mode = 'frame';
        this.token = 0;

        this.el = document.createElement('div');
        this.el.className = 'clipper-viewer';
        this.el.innerHTML =
            '<div class="clipper-viewport">' +
            '  <div class="clipper-vp-trick hidden"></div>' +
            '  <img class="clipper-vp-img hidden" alt="">' +
            '  <video class="clipper-vp-video hidden" playsinline preload="metadata"></video>' +
            '  <span class="clipper-vp-badge"></span>' +
            '  <div class="clipper-vp-spinner" aria-hidden="true"></div>' +
            '</div>' +
            '<div class="clipper-scrub">' +
            '  <button type="button" class="clipper-scrub-play" aria-label="Play preview" title="Play preview (Space)"><span class="material-icons play_arrow" aria-hidden="true"></span></button>' +
            '  <span class="clipper-scrub-time"></span>' +
            '  <div class="clipper-scrub-track" tabindex="0" role="slider" aria-label="Scrub through the preview">' +
            '    <div class="clipper-scrub-rail"><div class="clipper-scrub-buf"></div><div class="clipper-scrub-fill"></div></div>' +
            '    <div class="clipper-scrub-head"></div>' +
            '    <div class="clipper-scrub-tip"></div>' +
            '  </div>' +
            '  <span class="clipper-scrub-len"></span>' +
            '</div>';
        var q = this.el.querySelector.bind(this.el);
        this.viewport = q('.clipper-viewport');
        this.trick = q('.clipper-vp-trick');
        this.img = q('.clipper-vp-img');
        this.video = q('.clipper-vp-video');
        this.badge = q('.clipper-vp-badge');
        this.playBtn = q('.clipper-scrub-play');
        this.timeEl = q('.clipper-scrub-time');
        this.lenEl = q('.clipper-scrub-len');
        this.track = q('.clipper-scrub-track');
        this.fill = q('.clipper-scrub-fill');
        this.buf = q('.clipper-scrub-buf');
        this.head = q('.clipper-scrub-head');
        this.tip = q('.clipper-scrub-tip');

        this.frames = new FrameLoader(function (src, token) {
            if (token !== self.token || self.mode !== 'frame') return;
            self.img.src = src;
            self.img.classList.remove('hidden');
            self.trick.classList.add('hidden');
            self.el.classList.remove('loading');
        });

        this.bindScrub();
        this.bindVideo();
        this.playBtn.addEventListener('click', function () {
            if (self.playing) self.pause();
            else self.play();
        });
    }

    ScrubViewer.prototype.setRange = function (start, end) {
        this.start = start;
        this.end = Math.max(end, start + 0.1);
        if (this.t < this.start || this.t > this.end) {
            this.t = clamp(this.t, this.start, this.end);
            if (this.playing && this.t >= this.end) this.pause();
        }
        this.render();
    };

    /** Shows the frame at t (e.g. a range edge being dragged); label goes in the corner. */
    ScrubViewer.prototype.show = function (t, label) {
        this.pause();
        this.t = clamp(t, this.start, this.end);
        this.label = label || '';
        this.showFrame(this.t);
        this.render();
    };

    ScrubViewer.prototype.render = function () {
        var span = this.end - this.start;
        var p = span > 0 ? clamp((this.t - this.start) / span, 0, 1) * 100 : 0;
        this.fill.style.width = p + '%';
        this.head.style.left = p + '%';
        this.timeEl.textContent = formatTime(this.t);
        this.lenEl.textContent = formatDuration(span);
        this.track.setAttribute('aria-valuetext', formatTime(this.t));
        this.badge.textContent = this.label || formatTime(this.t);

        var w = this.win;
        if (w && w.audio === this.audio()) {
            var l = clamp((w.ws - this.start) / span, 0, 1) * 100;
            var r = clamp((w.we - this.start) / span, 0, 1) * 100;
            this.buf.style.left = l + '%';
            this.buf.style.width = Math.max(0, r - l) + '%';
        } else {
            this.buf.style.width = '0';
        }
    };

    ScrubViewer.prototype.audio = function () {
        var a = this.opts.audio ? this.opts.audio() : null;
        return a === '' || a == null ? null : a;
    };

    ScrubViewer.prototype.frameWidth = function () {
        var w = (this.viewport.clientWidth || 640) * (window.devicePixelRatio || 1);
        return clamp(Math.ceil(w / 160) * 160, 320, 1280);
    };

    ScrubViewer.prototype.showFrame = function (t) {
        this.mode = 'frame';
        this.video.classList.add('hidden');
        var token = ++this.token;
        var box = this.viewport.getBoundingClientRect();
        var tp = this.media.Trickplay;
        if (tp && box.width > 0) {
            // Fit the thumbnail's aspect ratio into the viewport.
            var scale = Math.min(box.width / tp.Width, box.height / tp.Height);
            var w = tp.Width * scale;
            var h = tp.Height * scale;
            this.trick.style.width = w + 'px';
            this.trick.style.height = h + 'px';
            paintTrickplay(this.trick, this.media, t, w, h);
            this.trick.classList.remove('hidden');
            this.img.classList.add('hidden');
        }
        if (this.opts.frames === false) return;
        this.el.classList.add('loading');
        var self = this;
        var src = frameUrl(this.media, t, this.frameWidth());
        clearTimeout(this.frameTimer);
        // With trickplay the coarse thumbnail is already up: fetch the sharp frame once scrubbing pauses.
        this.frameTimer = setTimeout(function () {
            self.frames.load(src, token);
        }, tp ? 150 : 0);
    };

    ScrubViewer.prototype.showVideo = function () {
        this.mode = 'video';
        this.token++;
        this.frames.cancel();
        this.video.classList.remove('hidden');
        this.img.classList.add('hidden');
        this.trick.classList.add('hidden');
    };

    ScrubViewer.prototype.windowCovers = function (t) {
        var w = this.win;
        return !!w && w.audio === this.audio() && t >= w.ws - 0.01 && t < w.we - 0.05;
    };

    /** Makes sure a preview window covering t is loaded; seeks to t and plays when playing. */
    ScrubViewer.prototype.ensureWindow = function (t) {
        if (this.windowCovers(t)) {
            if (this.win.ready) {
                this.video.currentTime = t - this.win.ws;
                this.showVideo();
                if (this.playing) this.video.play().catch(function () { /* autoplay blocked */ });
            } else {
                this.win.pendingT = t;
            }
            return;
        }
        var ws = Math.max(0, t);
        var we = Math.min(this.end, ws + PREVIEW_WINDOW);
        if (we - ws < 0.6) ws = Math.max(0, we - 0.6);
        this.win = { ws: ws, we: we, audio: this.audio(), ready: false, pendingT: t };
        this.el.classList.add('loading');
        var params = {
            itemId: this.media.ItemId,
            mediaSourceId: this.media.MediaSourceId,
            startSeconds: ws.toFixed(2),
            endSeconds: we.toFixed(2)
        };
        if (this.win.audio !== null) params.audioStreamIndex = this.win.audio;
        this.video.src = mediaUrl('Clipper/Preview', params);
        this.video.load();
        this.render();
    };

    ScrubViewer.prototype.bindVideo = function () {
        var self = this;
        var v = this.video;
        v.addEventListener('loadedmetadata', function () {
            if (!self.win) return;
            self.win.ready = true;
            v.currentTime = clamp(self.win.pendingT - self.win.ws, 0, Math.max(0, v.duration - 0.05));
        });
        v.addEventListener('seeked', function () {
            self.el.classList.remove('loading');
            if (self.playing) {
                self.showVideo();
                v.play().catch(function () { /* autoplay blocked: controls stay usable */ });
            }
        });
        v.addEventListener('waiting', function () {
            self.el.classList.add('loading');
        });
        v.addEventListener('playing', function () {
            self.el.classList.remove('loading');
        });
        v.addEventListener('timeupdate', function () {
            if (!self.playing || !self.win || !self.win.ready || self.mode !== 'video') return;
            self.t = self.win.ws + v.currentTime;
            self.label = '';
            if (self.t >= self.end - 0.04) {
                self.t = self.end;
                self.pause();
            } else if (v.currentTime >= (self.win.we - self.win.ws) - 0.12 && self.win.we < self.end - 0.1) {
                // Continue with the next window.
                self.ensureWindow(self.win.we);
            }
            self.render();
        });
        v.addEventListener('ended', function () {
            if (!self.playing || !self.win) return;
            if (self.win.we < self.end - 0.1) self.ensureWindow(self.win.we);
            else self.pause();
        });
        v.addEventListener('error', function () {
            if (!v.getAttribute('src')) return;
            self.el.classList.remove('loading');
            self.win = null;
            if (self.playing) {
                self.pause();
                toast('The preview could not be played.', true);
            }
        });
    };

    ScrubViewer.prototype.play = function () {
        if (this.t >= this.end - 0.1) this.t = this.start;
        this.playing = true;
        this.label = '';
        this.playBtn.innerHTML = '<span class="material-icons pause" aria-hidden="true"></span>';
        this.playBtn.setAttribute('aria-label', 'Pause preview');
        this.ensureWindow(this.t);
        this.render();
    };

    ScrubViewer.prototype.pause = function () {
        this.playing = false;
        if (!this.video.paused) this.video.pause();
        this.el.classList.remove('loading');
        this.playBtn.innerHTML = '<span class="material-icons play_arrow" aria-hidden="true"></span>';
        this.playBtn.setAttribute('aria-label', 'Play preview');
    };

    ScrubViewer.prototype.scrubTo = function (t) {
        this.t = clamp(t, this.start, this.end);
        this.label = '';
        if (this.win && this.win.ready && this.windowCovers(this.t)) {
            this.video.currentTime = this.t - this.win.ws;
            this.showVideo();
        } else {
            this.showFrame(this.t);
        }
        this.render();
    };

    ScrubViewer.prototype.bindScrub = function () {
        var self = this;
        var track = this.track;
        var dragging = false;
        var resume = false;
        var timeAt = function (clientX) {
            var r = track.getBoundingClientRect();
            return self.start + clamp((clientX - r.left) / r.width, 0, 1) * (self.end - self.start);
        };
        track.addEventListener('pointerdown', function (e) {
            if (e.button !== 0) return;
            e.preventDefault();
            dragging = true;
            resume = self.playing;
            if (self.playing) self.pause();
            track.classList.add('dragging');
            track.setPointerCapture(e.pointerId);
            track.focus({ preventScroll: true });
            self.scrubTo(timeAt(e.clientX));
        });
        track.addEventListener('pointermove', function (e) {
            var t = timeAt(e.clientX);
            var r = track.getBoundingClientRect();
            self.tip.style.display = 'block';
            self.tip.style.left = clamp(e.clientX - r.left, 0, r.width) + 'px';
            self.tip.textContent = formatTime(t);
            if (dragging) self.scrubTo(t);
        });
        var stop = function () {
            if (!dragging) return;
            dragging = false;
            track.classList.remove('dragging');
            if (resume) self.play();
        };
        track.addEventListener('pointerup', stop);
        track.addEventListener('pointercancel', stop);
        track.addEventListener('pointerleave', function () {
            self.tip.style.display = 'none';
        });
        track.addEventListener('keydown', function (e) {
            var step = e.shiftKey ? 5 : 1;
            if (e.key === 'ArrowLeft') self.scrubTo(self.t - step);
            else if (e.key === 'ArrowRight') self.scrubTo(self.t + step);
            else if (e.key === 'Home') self.scrubTo(self.start);
            else if (e.key === 'End') self.scrubTo(self.end);
            else if (e.key === ' ' || e.key === 'k') {
                if (self.playing) self.pause();
                else self.play();
            } else return;
            e.preventDefault();
        });
    };

    ScrubViewer.prototype.destroy = function () {
        this.pause();
        this.frames.cancel();
        clearTimeout(this.frameTimer);
        this.video.removeAttribute('src');
        this.video.load();
    };

    // ------------------------------------------------------------------ clip dialog

    function openClipDialog(preset) {
        if (activeModal) return;
        var playhead = readPlayerPosition();
        new ClipDialog(playhead, preset || null);
    }

    function ClipDialog(playhead, preset) {
        var self = this;
        this.playheadFromPlayer = playhead;
        this.preset = preset;
        this.job = null;
        this.pollTimer = null;
        this.modal = new Modal({
            title: 'Create clip',
            icon: 'content_cut',
            onAction: function (name) {
                self.onAction(name);
            },
            onClose: function () {
                self.onClose();
            }
        });

        request('GET', 'Clipper/Context').then(function (ctx) {
            if (!self.modal.closed) self.render(ctx);
        }).catch(function (error) {
            if (self.modal.closed) return;
            self.modal.body.innerHTML = '<div class="clipper-error visible"></div><div class="clipper-footer"><button type="button" class="clipper-btn" data-action="close">Close</button></div>';
            self.modal.body.querySelector('.clipper-error').textContent = error.message || 'Could not load clip information.';
        });
    }

    ClipDialog.prototype.render = function (ctx) {
        var self = this;
        this.ctx = ctx;
        var defaults = ctx.Defaults || {};
        var maxLength = defaults.MaxLengthSeconds > 0 ? defaults.MaxLengthSeconds : Infinity;

        var playhead = isFinite(this.playheadFromPlayer) ? this.playheadFromPlayer : (ctx.PositionSeconds || 0);
        var duration = ctx.DurationSeconds > 0 ? ctx.DurationSeconds : Math.max(playhead + 600, 600);
        playhead = clamp(playhead, 0, duration);

        var start;
        var end;
        if (this.preset) {
            start = clamp(this.preset.start, 0, duration);
            end = clamp(this.preset.end, start + CLIP_MIN_LENGTH, duration);
        } else {
            var lead = defaults.LeadSeconds || 0;
            var length = Math.min(defaults.LengthSeconds || 30, maxLength);
            start = clamp(playhead - lead, 0, duration);
            end = Math.min(start + length, duration);
            if (end - start < length) start = Math.max(0, end - length);
        }

        var targetOptions = (ctx.Targets || []).map(function (t) {
            return '<option value="' + escapeHtml(t.Id) + '">' + escapeHtml(t.Label) + '</option>';
        }).join('');
        var audioOptions = (ctx.AudioTracks || []).map(function (t) {
            return '<option value="' + t.Index + '">' + escapeHtml(t.Title) + '</option>';
        }).join('');
        if ((ctx.AudioTracks || []).length > 1) {
            audioOptions += '<option value="-1">All audio tracks</option>';
        }

        var body = this.modal.body;
        body.innerHTML =
            '<p class="clipper-source" title="' + escapeHtml(ctx.ItemName) + '">' + escapeHtml(ctx.ItemName) + '</p>' +
            '<div class="clipper-slot-viewer"></div>' +
            '<div class="clipper-slot-range"></div>' +
            '<div class="clipper-fields">' +
            '  <div class="clipper-field wide"><label for="clipperTitleInput">Title</label><input type="text" id="clipperTitleInput" maxlength="200" autocomplete="off"></div>' +
            '  <div class="clipper-field"><label for="clipperTarget">Save to library</label><select id="clipperTarget">' + targetOptions + '</select><div class="clipper-hint clipper-targethint"></div></div>' +
            '  <div class="clipper-field"><label for="clipperMode">Quality</label><select id="clipperMode">' +
            '    <option value="encode">Precise: re-encode to MP4 (H.264)</option>' +
            '    <option value="copy">Fast: copy original streams (cuts at keyframes)</option>' +
            '  </select><div class="clipper-hint clipper-modehint"></div></div>' +
            (audioOptions ? '  <div class="clipper-field"><label for="clipperAudio">Audio</label><select id="clipperAudio">' + audioOptions + '</select></div>' : '') +
            '</div>' +
            '<div class="clipper-error"></div>' +
            '<div class="clipper-footer">' +
            '  <div class="clipper-progress"><div class="clipper-bar"><div></div></div><span class="text"></span></div>' +
            '  <button type="button" class="clipper-btn" data-action="cancel">Cancel</button>' +
            '  <button type="button" class="clipper-btn primary" data-action="create"><span class="material-icons content_cut" aria-hidden="true"></span>Create clip</button>' +
            '</div>';

        var q = body.querySelector.bind(body);
        this.el = {
            title: q('#clipperTitleInput'),
            target: q('#clipperTarget'),
            targetHint: q('.clipper-targethint'),
            mode: q('#clipperMode'),
            modeHint: q('.clipper-modehint'),
            audio: q('#clipperAudio'),
            error: q('.clipper-error'),
            progress: q('.clipper-progress'),
            progressBar: q('.clipper-bar div'),
            progressText: q('.clipper-progress .text'),
            create: q('[data-action=create]'),
            cancel: q('[data-action=cancel]')
        };

        this.viewer = new ScrubViewer(ctx, {
            audio: function () {
                return self.el.audio && self.el.audio.value !== '' ? parseInt(self.el.audio.value, 10) : null;
            }
        });
        q('.clipper-slot-viewer').appendChild(this.viewer.el);

        this.range = new RangeEditor({
            duration: duration,
            playhead: playhead,
            start: start,
            end: end,
            minLength: CLIP_MIN_LENGTH,
            maxLength: maxLength,
            bands: ctx.Chapters || [],
            blocked: false,
            labels: { start: 'Start', end: 'End', selection: 'Clip' },
            onChange: function (which) {
                self.rangeChanged(which);
            }
        });
        q('.clipper-slot-range').appendChild(this.range.el);

        this.el.title.value = this.preset && this.preset.title ? this.preset.title : (ctx.SuggestedTitle || '');

        if (!(ctx.Targets || []).length) {
            this.el.target.innerHTML = '<option value="">No library available</option>';
            this.el.target.disabled = true;
            this.showError('There is no library you can save clips to. An administrator can enable libraries in the Clipper plugin settings.');
        } else {
            var savedTarget = storageGet('target');
            if (savedTarget && ctx.Targets.some(function (t) { return t.Id === savedTarget; })) {
                this.el.target.value = savedTarget;
            }
        }

        this.el.mode.value = storageGet('mode') || defaults.Mode || 'encode';
        if (this.el.audio) {
            this.el.audio.value = String(ctx.AudioStreamIndex != null ? ctx.AudioStreamIndex : (ctx.AudioTracks[0] || {}).Index);
            this.el.audio.addEventListener('change', function () {
                self.viewer.pause();
                self.viewer.render();
            });
        }

        this.el.target.addEventListener('change', function () {
            storageSet('target', self.el.target.value);
            self.updateHints();
        });
        this.el.mode.addEventListener('change', function () {
            storageSet('mode', self.el.mode.value);
            self.updateHints();
        });

        this.range.update();
        this.viewer.setRange(this.range.start, this.range.end);
        this.viewer.show(this.range.start, 'Start ' + formatTime(this.range.start));
        this.updateHints();
        this.updateCreate();
    };

    ClipDialog.prototype.rangeChanged = function (which) {
        var r = this.range;
        this.viewer.setRange(r.start, r.end);
        if (which === 'end') this.viewer.show(Math.max(r.start, r.end - 0.1), 'End ' + formatTime(r.end));
        else this.viewer.show(r.start, 'Start ' + formatTime(r.start));
        this.updateCreate();
    };

    ClipDialog.prototype.updateCreate = function () {
        if (!this.job) this.el.create.disabled = !!this.range.error || !(this.ctx.Targets || []).length;
    };

    ClipDialog.prototype.updateHints = function () {
        var target = (this.ctx.Targets || []).filter(function (t) {
            return t.Id === this.el.target.value;
        }, this)[0];
        this.el.targetHint.textContent = target && target.Path ? target.Path : '';
        this.el.modeHint.textContent = this.el.mode.value === 'copy'
            ? 'Instant and lossless, but the clip starts at the keyframe before your start point.'
            : 'Exact start and end. Takes a moment to encode.' + (this.ctx.IsHdr ? ' HDR is converted to SDR.' : '');
    };

    ClipDialog.prototype.showError = function (message) {
        if (!this.el || !this.el.error) return;
        this.el.error.textContent = message || '';
        this.el.error.classList.toggle('visible', !!message);
    };

    ClipDialog.prototype.onAction = function (action) {
        if (action === 'cancel') this.modal.close();
        else if (action === 'create') this.create();
        else if (action === 'canceljob') this.cancelJob();
    };

    ClipDialog.prototype.create = function () {
        var self = this;
        var el = this.el;
        var title = el.title.value.trim();
        if (!title) {
            el.title.classList.add('invalid');
            el.title.focus();
            this.showError('Give the clip a title.');
            return;
        }
        el.title.classList.remove('invalid');
        this.showError('');
        this.viewer.pause();

        var body = {
            ItemId: this.ctx.ItemId,
            MediaSourceId: this.ctx.MediaSourceId,
            StartSeconds: this.range.start,
            EndSeconds: this.range.end,
            Title: title,
            TargetId: el.target.value,
            Mode: el.mode.value,
            AudioStreamIndex: el.audio && el.audio.value !== '' ? parseInt(el.audio.value, 10) : null
        };

        el.create.disabled = true;
        request('POST', 'Clipper/Clips', null, body).then(function (job) {
            self.job = job;
            self.setFormDisabled(true);
            el.cancel.textContent = 'Close';
            el.cancel.setAttribute('data-action', 'close');
            el.create.innerHTML = '<span class="material-icons stop" aria-hidden="true"></span>Stop';
            el.create.classList.remove('primary');
            el.create.setAttribute('data-action', 'canceljob');
            el.create.disabled = false;
            self.showProgress(job);
            self.poll();
        }).catch(function (error) {
            el.create.disabled = false;
            self.showError(error.message);
        });
    };

    ClipDialog.prototype.setFormDisabled = function (disabled) {
        var controls = this.modal.body.querySelectorAll('.clipper-fields input, .clipper-fields select');
        for (var i = 0; i < controls.length; i++) controls[i].disabled = disabled;
        this.range.setDisabled(disabled);
    };

    ClipDialog.prototype.poll = function () {
        var self = this;
        clearTimeout(this.pollTimer);
        this.pollTimer = setTimeout(function () {
            if (!self.job) return;
            request('GET', 'Clipper/Jobs/' + self.job.Id).then(function (job) {
                self.job = job;
                if (self.modal.closed) return;
                self.showProgress(job);
                if (job.State === 'Queued' || job.State === 'Running') self.poll();
                else self.finish(job);
            }).catch(function () {
                if (!self.modal.closed) self.poll();
            });
        }, 900);
    };

    ClipDialog.prototype.showProgress = function (job) {
        var el = this.el;
        el.progress.classList.add('visible');
        el.progressBar.style.width = Math.round((job.Progress || 0) * 100) + '%';
        if (job.State === 'Queued') {
            el.progressText.textContent = job.QueuePosition > 1 ? 'Waiting (#' + job.QueuePosition + ' in line)…' : 'Starting…';
        } else if (job.State === 'Running') {
            el.progressText.textContent = 'Creating clip… ' + Math.round((job.Progress || 0) * 100) + '%';
        }
    };

    ClipDialog.prototype.finish = function (job) {
        var el = this.el;
        el.create.style.display = 'none';
        el.cancel.textContent = 'Done';
        if (job.State === 'Completed') {
            el.progressBar.style.width = '100%';
            el.progressText.innerHTML = '<span class="clipper-done">✓ Saved</span> to ' + escapeHtml(job.LibraryName) + ' as ' + escapeHtml(job.FileName || job.Title);
            el.progressText.title = job.OutputPath || job.FileName || '';
            el.cancel.classList.add('primary');
            el.cancel.focus();
        } else if (job.State === 'Cancelled') {
            el.progressText.textContent = 'Cancelled.';
            this.allowRetry();
        } else {
            el.progress.classList.remove('visible');
            this.showError(job.Error || 'Creating the clip failed.');
            this.allowRetry();
        }
    };

    ClipDialog.prototype.allowRetry = function () {
        var el = this.el;
        this.job = null;
        this.setFormDisabled(false);
        el.create.style.display = '';
        el.create.innerHTML = '<span class="material-icons content_cut" aria-hidden="true"></span>Create clip';
        el.create.classList.add('primary');
        el.create.setAttribute('data-action', 'create');
        el.cancel.textContent = 'Cancel';
        el.cancel.setAttribute('data-action', 'cancel');
        el.cancel.classList.remove('primary');
        this.updateCreate();
    };

    ClipDialog.prototype.cancelJob = function () {
        var self = this;
        if (!this.job) return;
        this.el.create.disabled = true;
        request('DELETE', 'Clipper/Jobs/' + this.job.Id).then(function (job) {
            self.job = job;
            if (job.State === 'Cancelled') {
                clearTimeout(self.pollTimer);
                self.finish(job);
            }
        }).catch(function (error) {
            self.el.create.disabled = false;
            self.showError(error.message);
        });
    };

    ClipDialog.prototype.onClose = function () {
        clearTimeout(this.pollTimer);
        if (this.viewer) this.viewer.destroy();

        // A clip that is still being made keeps going; tell the user when it is done.
        if (this.job && (this.job.State === 'Queued' || this.job.State === 'Running')) {
            watchInBackground(this.job);
        }
    };

    function watchInBackground(job) {
        if (backgroundJobs[job.Id]) return;
        backgroundJobs[job.Id] = true;
        toast('Still creating "' + job.Title + '" in the background.');
        var check = function () {
            request('GET', 'Clipper/Jobs/' + job.Id).then(function (current) {
                if (current.State === 'Queued' || current.State === 'Running') {
                    setTimeout(check, 2000);
                    return;
                }
                delete backgroundJobs[job.Id];
                if (current.State === 'Completed') toast('Clip "' + current.Title + '" saved to ' + current.LibraryName + '.');
                else if (current.State === 'Failed') toast('Clip "' + current.Title + '" failed: ' + (current.Error || 'unknown error'), true);
            }).catch(function () {
                setTimeout(check, 5000);
            });
        };
        setTimeout(check, 2000);
    }

    // ------------------------------------------------------------------ chapters

    function chapterAt(chapters, t) {
        for (var i = 0; i < chapters.length; i++) {
            if (t >= chapters[i].StartSeconds && t < chapters[i].EndSeconds) return i;
        }
        return -1;
    }

    /** Overlap check shared by the chapter editor (the server checks again). */
    function overlapping(chapters, start, end, exceptId) {
        for (var i = 0; i < chapters.length; i++) {
            var c = chapters[i];
            if (c.Id !== exceptId && start < c.EndSeconds - 0.001 && c.StartSeconds < end - 0.001) return c;
        }
        return null;
    }

    /** A sensible region for a new chapter: from t (or the end of the chapter t is in) for up to a minute. */
    function freeRegionFrom(chapters, t, duration) {
        var inside = chapterAt(chapters, t);
        if (inside >= 0) t = chapters[inside].EndSeconds;
        var hi = duration;
        for (var i = 0; i < chapters.length; i++) {
            if (chapters[i].StartSeconds >= t - 0.001) hi = Math.min(hi, chapters[i].StartSeconds);
        }
        var start = t;
        var end = Math.min(hi, start + 60);
        if (end - start < CHAPTER_MIN_LENGTH) {
            // No room after t: try the gap before it.
            var lo = 0;
            for (var j = 0; j < chapters.length; j++) {
                if (chapters[j].EndSeconds <= t + 0.001) lo = Math.max(lo, chapters[j].EndSeconds);
            }
            if (inside < 0 && t - lo >= CHAPTER_MIN_LENGTH) {
                return { start: Math.max(lo, t - 60), end: t };
            }
            return null;
        }
        return { start: start, end: end };
    }

    /**
     * Add or edit a chapter: name and region, with the other chapters shown as blocked regions on the timeline.
     * data: the player's NowPlaying info; chapter: the chapter to edit, or null to add one.
     */
    function ChapterEditor(data, chapter, playhead) {
        var self = this;
        this.data = data;
        this.chapter = chapter;
        this.others = data.Chapters.filter(function (c) {
            return !chapter || c.Id !== chapter.Id;
        });

        var region = chapter
            ? { start: chapter.StartSeconds, end: chapter.EndSeconds }
            : freeRegionFrom(data.Chapters, isFinite(playhead) ? playhead : 0, data.DurationSeconds);
        if (!region) {
            toast('There is no free room for a chapter here. Move to a part of the video that has no chapter yet.', true);
            return;
        }

        this.modal = new Modal({
            title: chapter ? 'Edit chapter' : 'Add chapter',
            icon: 'bookmark',
            onAction: function (name) {
                self.onAction(name);
            },
            onClose: function () {
                if (self.viewer) self.viewer.destroy();
            }
        });

        var body = this.modal.body;
        body.innerHTML =
            '<div class="clipper-field wide" style="margin-bottom:.8em"><label for="clipperChapterName">Name</label><input type="text" id="clipperChapterName" maxlength="200" autocomplete="off"></div>' +
            '<div class="clipper-slot-viewer"></div>' +
            '<div class="clipper-slot-range"></div>' +
            '<div class="clipper-error"></div>' +
            '<div class="clipper-footer">' +
            (chapter ? '  <button type="button" class="clipper-btn danger" data-action="delete"><span class="material-icons delete" aria-hidden="true"></span>Delete</button>' : '') +
            '  <span class="spacer"></span>' +
            '  <button type="button" class="clipper-btn" data-action="cancel">Cancel</button>' +
            '  <button type="button" class="clipper-btn primary" data-action="save"><span class="material-icons check" aria-hidden="true"></span>' + (chapter ? 'Save' : 'Add chapter') + '</button>' +
            '</div>';

        var q = body.querySelector.bind(body);
        this.nameInput = q('#clipperChapterName');
        this.errorEl = q('.clipper-error');
        this.saveBtn = q('[data-action=save]');
        this.nameInput.value = chapter ? chapter.Name : 'Chapter ' + (data.Chapters.length + 1);

        this.viewer = new ScrubViewer(data, {});
        q('.clipper-slot-viewer').appendChild(this.viewer.el);

        this.range = new RangeEditor({
            duration: data.DurationSeconds,
            playhead: playhead,
            start: region.start,
            end: region.end,
            minLength: CHAPTER_MIN_LENGTH,
            bands: this.others,
            blocked: true,
            labels: { start: 'Chapter start', end: 'Chapter end', selection: 'This chapter' },
            validate: function (start, end) {
                var clash = overlapping(self.others, start, end, null);
                return clash ? 'Overlaps "' + clash.Name + '"' : '';
            },
            onChange: function (which) {
                self.rangeChanged(which);
            }
        });
        q('.clipper-slot-range').appendChild(this.range.el);

        this.nameInput.addEventListener('input', function () {
            self.nameInput.classList.remove('invalid');
            self.updateSave();
        });
        this.nameInput.addEventListener('keydown', function (e) {
            if (e.key === 'Enter') {
                e.preventDefault();
                self.save();
            }
        });

        this.range.update();
        this.viewer.setRange(this.range.start, this.range.end);
        this.viewer.show(this.range.start, 'Start ' + formatTime(this.range.start));
        this.updateSave();
        if (!chapter) {
            this.nameInput.focus();
            this.nameInput.select();
        }
    }

    ChapterEditor.prototype.rangeChanged = function (which) {
        var r = this.range;
        this.viewer.setRange(r.start, r.end);
        if (which === 'end') this.viewer.show(Math.max(r.start, r.end - 0.1), 'End ' + formatTime(r.end));
        else this.viewer.show(r.start, 'Start ' + formatTime(r.start));
        this.updateSave();
    };

    ChapterEditor.prototype.updateSave = function () {
        this.saveBtn.disabled = !!this.range.error || !this.nameInput.value.trim();
    };

    ChapterEditor.prototype.showError = function (message) {
        this.errorEl.textContent = message || '';
        this.errorEl.classList.toggle('visible', !!message);
    };

    ChapterEditor.prototype.onAction = function (action) {
        if (action === 'cancel') this.modal.close();
        else if (action === 'save') this.save();
        else if (action === 'delete') this.remove();
    };

    ChapterEditor.prototype.save = function () {
        var self = this;
        var name = this.nameInput.value.trim();
        if (!name) {
            this.nameInput.classList.add('invalid');
            this.nameInput.focus();
            return;
        }
        if (this.range.error) return;
        var body = { Name: name, StartSeconds: this.range.start, EndSeconds: this.range.end };
        var path = 'Clipper/Chapters/' + this.data.ItemId + (this.chapter ? '/' + this.chapter.Id : '');
        this.saveBtn.disabled = true;
        request(this.chapter ? 'PUT' : 'POST', path, null, body).then(function (result) {
            setChapters(result.Chapters);
            toast(self.chapter ? 'Chapter saved.' : 'Chapter "' + name + '" added.');
            self.modal.close();
        }).catch(function (error) {
            self.saveBtn.disabled = false;
            self.showError(error.message);
        });
    };

    ChapterEditor.prototype.remove = function () {
        var self = this;
        deleteChapter(this.chapter).then(function () {
            self.modal.close();
        }).catch(function (error) {
            self.showError(error.message);
        });
    };

    function deleteChapter(chapter) {
        return request('DELETE', 'Clipper/Chapters/' + player.data.ItemId + '/' + chapter.Id).then(function (result) {
            setChapters(result.Chapters);
            toast('Chapter "' + chapter.Name + '" deleted.');
        });
    }

    function openChapterEditor(chapter) {
        if (!player.data || activeModal) return;
        var playhead = readPlayerPosition();
        new ChapterEditor(player.data, chapter || null, playhead);
    }

    // ------------------------------------------------------------------ chapter list panel

    var panel = null;

    function togglePanel() {
        if (panel) closePanel();
        else openPanel();
    }

    function openPanel() {
        if (panel || !player.data) return;
        injectStyles();
        var el = document.createElement('div');
        el.className = 'clipper-chpanel';
        el.setAttribute('role', 'dialog');
        el.setAttribute('aria-label', 'Chapters');
        if (window.matchMedia && window.matchMedia('(hover: none)').matches) el.classList.add('touch');
        el.innerHTML =
            '<div class="clipper-chpanel-head"><span class="title">Chapters</span><span class="count"></span>' +
            '<button type="button" class="clipper-btn" data-panel="add"><span class="material-icons add" aria-hidden="true"></span>Add</button>' +
            '<button type="button" class="clipper-iconbtn" data-panel="close" aria-label="Close chapters"><span class="material-icons close" aria-hidden="true"></span></button></div>' +
            '<div class="clipper-chpanel-list"></div>';
        (document.fullscreenElement || document.body).appendChild(el);
        panel = { el: el, list: el.querySelector('.clipper-chpanel-list'), confirmId: null, renderedKey: null };

        isolate(el, closePanel);
        el.addEventListener('pointerdown', function (e) {
            e.stopPropagation();
        });
        el.addEventListener('click', function (e) {
            e.stopPropagation();
            var btn = e.target.closest('[data-panel]');
            if (!btn) return;
            var action = btn.getAttribute('data-panel');
            var id = btn.getAttribute('data-id');
            var chapter = player.data && player.data.Chapters.filter(function (c) {
                return c.Id === id;
            })[0];
            if (action === 'close') closePanel();
            else if (action === 'add') openChapterEditor(null);
            else if (action === 'jump' && chapter) seekPlayer(chapter.StartSeconds + 0.01);
            else if (action === 'edit' && chapter) openChapterEditor(chapter);
            else if (action === 'clip' && chapter) openClipDialog({ start: chapter.StartSeconds, end: chapter.EndSeconds, title: chapter.Name });
            else if (action === 'delete' && chapter) {
                panel.confirmId = chapter.Id;
                renderPanel(true);
            } else if (action === 'confirm-no') {
                panel.confirmId = null;
                renderPanel(true);
            } else if (action === 'confirm-yes' && chapter) {
                panel.confirmId = null;
                deleteChapter(chapter).catch(function (err) {
                    toast(err.message, true);
                });
            }
        });
        renderPanel(true);
    }

    function closePanel() {
        if (!panel) return;
        panel.el.remove();
        panel = null;
    }

    /** Re-renders the list when the chapters change; otherwise only updates the "Now playing" row. */
    function renderPanel(force) {
        if (!panel) return;
        var data = player.data;
        if (!data) {
            closePanel();
            return;
        }
        var t = playerTime();
        var cur = chapterAt(data.Chapters, t);
        var canEdit = data.CanEditChapters;
        panel.el.querySelector('[data-panel=add]').style.display = canEdit ? '' : 'none';
        panel.el.querySelector('.count').textContent = data.Chapters.length ? String(data.Chapters.length) : '';

        var key = JSON.stringify([data.ItemId, data.Chapters, canEdit, panel.confirmId]);
        if (force || key !== panel.renderedKey) {
            panel.renderedKey = key;
            if (!data.Chapters.length) {
                panel.list.innerHTML = '<div class="clipper-chempty">No chapters yet.' +
                    (canEdit ? '<br>Add one to name a part of this video; it shows up on the timeline.' : '') + '</div>';
            } else {
                panel.list.innerHTML = data.Chapters.map(function (c, i) {
                    var actions = '';
                    if (data.CanClip) actions += '<button type="button" data-panel="clip" data-id="' + c.Id + '" title="Make a clip of this chapter" aria-label="Make a clip of ' + escapeHtml(c.Name) + '"><span class="material-icons content_cut" aria-hidden="true"></span></button>';
                    if (canEdit) {
                        actions += '<button type="button" data-panel="edit" data-id="' + c.Id + '" title="Edit" aria-label="Edit ' + escapeHtml(c.Name) + '"><span class="material-icons edit" aria-hidden="true"></span></button>' +
                            '<button type="button" data-panel="delete" data-id="' + c.Id + '" title="Delete" aria-label="Delete ' + escapeHtml(c.Name) + '"><span class="material-icons delete" aria-hidden="true"></span></button>';
                    }
                    var confirm = panel.confirmId === c.Id
                        ? '<div class="clipper-chconfirm"><span>Delete "' + escapeHtml(c.Name) + '"?</span>' +
                          '<button type="button" class="clipper-btn" data-panel="confirm-no" data-id="' + c.Id + '">Keep</button>' +
                          '<button type="button" class="clipper-btn primary" style="background:#c62828" data-panel="confirm-yes" data-id="' + c.Id + '">Delete</button></div>'
                        : '';
                    return '<div class="clipper-chrow" data-row="' + c.Id + '">' +
                        '<button type="button" data-panel="jump" data-id="' + c.Id + '" style="all:unset;display:flex;align-items:center;gap:12px;flex:1;min-width:0;cursor:pointer" aria-label="Chapter ' + (i + 1) + ', ' + escapeHtml(c.Name) + ', starts at ' + formatTime(c.StartSeconds, 0) + '">' +
                        '<div class="clipper-chthumb"><span class="num">' + pad(i + 1) + '</span><span class="time">' + formatTime(c.StartSeconds, 0) + '</span><div class="prog"></div></div>' +
                        '<div class="clipper-chtext"><span class="name">' + escapeHtml(c.Name) + '</span>' +
                        '<span class="meta">' + formatTime(c.StartSeconds, 0) + ' – ' + formatTime(c.EndSeconds, 0) + ' · ' + formatDuration(c.EndSeconds - c.StartSeconds) + '</span>' +
                        '<span class="now" style="display:none">Now playing</span></div></button>' +
                        (actions ? '<div class="clipper-chactions">' + actions + '</div>' : '') + confirm + '</div>';
                }).join('');
                loadPanelThumbs();
            }
        }

        var rows = panel.list.querySelectorAll('.clipper-chrow');
        for (var i = 0; i < rows.length; i++) {
            var isCur = i === cur;
            rows[i].classList.toggle('cur', isCur);
            rows[i].querySelector('.now').style.display = isCur ? '' : 'none';
            rows[i].querySelector('.meta').style.display = isCur ? 'none' : '';
            var c = data.Chapters[i];
            rows[i].querySelector('.prog').style.width = isCur ? clamp((t - c.StartSeconds) / (c.EndSeconds - c.StartSeconds), 0, 1) * 100 + '%' : '0';
        }
    }

    function loadPanelThumbs() {
        var data = player.data;
        var thumbs = panel.list.querySelectorAll('.clipper-chthumb');
        for (var i = 0; i < thumbs.length; i++) {
            var c = data.Chapters[i];
            var t = Math.min(c.StartSeconds + 1, (c.StartSeconds + c.EndSeconds) / 2);
            if (data.Trickplay) {
                paintTrickplay(thumbs[i], data, t, 96, 54);
                thumbs[i].classList.add('has-img');
            } else if (data.CanClip || data.CanEditChapters) {
                thumbs[i].style.backgroundImage = 'url("' + frameUrl(data, t, 192) + '")';
                thumbs[i].style.backgroundSize = 'cover';
                thumbs[i].classList.add('has-img');
            }
        }
    }

    // ------------------------------------------------------------------ carved player timeline

    var player = {
        data: null,
        src: null,
        slider: null,
        sliderHost: null,
        bar: null,
        popup: null,
        chip: null,
        segs: [],
        fetchTimer: null,
        inflight: false,
        retries: 0,
        hoverSeg: -1,
        popupFrames: null
    };

    function playerTime() {
        if (!player.slider || !player.data) return 0;
        return parseFloat(player.slider.value) / 100 * player.data.DurationSeconds;
    }

    function scheduleNowPlaying(delay) {
        clearTimeout(player.fetchTimer);
        player.fetchTimer = setTimeout(fetchNowPlaying, delay);
    }

    function fetchNowPlaying() {
        player.fetchTimer = null;
        if (!getOsdPage() || player.inflight) return;
        player.inflight = true;
        request('GET', 'Clipper/NowPlaying').then(function (data) {
            player.inflight = false;
            player.retries = 0;
            data.Chapters = data.Chapters || [];
            player.data = data;
            onPlayerData();
        }).catch(function (error) {
            player.inflight = false;
            // Right after playback starts the server may not know yet what is playing.
            if (error.status === 404 && player.retries++ < 10) scheduleNowPlaying(1500);
        });
    }

    function setChapters(chapters) {
        if (!player.data) return;
        player.data.Chapters = chapters || [];
        onPlayerData();
    }

    function onPlayerData() {
        renderSegments();
        updateChip();
        updatePlayerProgress();
        if (panel) renderPanel(true);
    }

    function buildSegments(chapters, duration) {
        var segs = [];
        var t = 0;
        chapters.forEach(function (c, i) {
            if (c.StartSeconds > t + 0.25) segs.push({ s: t, e: c.StartSeconds, ch: null, n: 0 });
            segs.push({ s: c.StartSeconds, e: c.EndSeconds, ch: c, n: i + 1 });
            t = c.EndSeconds;
        });
        if (duration > t + 0.25) segs.push({ s: t, e: duration, ch: null, n: 0 });
        return segs;
    }

    /** Draws one segment per chapter and per stretch between chapters, separated by 3px gaps. */
    function renderSegments() {
        if (!player.bar) return;
        var data = player.data;
        var carved = !!(data && data.Chapters.length && data.DurationSeconds > 0);
        player.sliderHost.classList.toggle('clipper-carved', carved);
        if (!carved) {
            player.segs = [];
            player.bar.firstChild.innerHTML = '';
            hidePopup();
            return;
        }
        var d = data.DurationSeconds;
        player.segs = buildSegments(data.Chapters, d);
        player.bar.firstChild.innerHTML = player.segs.map(function (seg) {
            var l = seg.s / d * 100;
            var r = seg.e / d * 100;
            var insetL = l > 0.001 ? 1.5 : 0;
            var insetR = r < 99.999 ? 1.5 : 0;
            return '<div class="clipper-seg ' + (seg.ch ? 'ch' : 'gap') + '" style="left:calc(' + l + '% + ' + insetL + 'px);width:calc(' + (r - l) + '% - ' + (insetL + insetR) + 'px)"><div class="buf"></div><div class="fill"></div></div>';
        }).join('');
    }

    function updatePlayerProgress() {
        if (!player.data) return;
        var t = playerTime();
        if (player.segs.length && player.bar) {
            var d = player.data.DurationSeconds;
            var upper = player.sliderHost.querySelector('.mdl-slider-background-upper');
            var bl = upper ? (parseFloat(upper.style.left) || 0) / 100 * d : 0;
            var be = upper ? bl + (parseFloat(upper.style.width) || 0) / 100 * d : 0;
            var nodes = player.bar.firstChild.children;
            for (var i = 0; i < nodes.length && i < player.segs.length; i++) {
                var seg = player.segs[i];
                var len = seg.e - seg.s;
                nodes[i].lastChild.style.width = clamp((t - seg.s) / len, 0, 1) * 100 + '%';
                var b0 = clamp((bl - seg.s) / len, 0, 1);
                var b1 = clamp((be - seg.s) / len, 0, 1);
                nodes[i].firstChild.style.left = b0 * 100 + '%';
                nodes[i].firstChild.style.width = Math.max(0, b1 - b0) * 100 + '%';
            }
        }
        updateChip(t);
        if (panel) renderPanel(false);
    }

    function updateChip(t) {
        var chip = player.chip;
        if (!chip) return;
        var data = player.data;
        if (!data || (!data.Chapters.length && !data.CanEditChapters)) {
            chip.classList.add('hide');
            return;
        }
        chip.classList.remove('hide');
        if (t === undefined) t = playerTime();
        var cur = chapterAt(data.Chapters, t);
        var n = chip.querySelector('.n');
        var title = chip.querySelector('.t');
        if (!data.Chapters.length) {
            n.textContent = '';
            title.textContent = 'Add chapters';
            chip.setAttribute('aria-label', 'Add chapters');
        } else if (cur >= 0) {
            n.textContent = 'Ch ' + (cur + 1);
            title.textContent = data.Chapters[cur].Name;
            chip.setAttribute('aria-label', 'Chapter ' + (cur + 1) + ' of ' + data.Chapters.length + ': ' + data.Chapters[cur].Name + '. Open chapter list');
        } else {
            n.textContent = '';
            title.textContent = 'Chapters (' + data.Chapters.length + ')';
            chip.setAttribute('aria-label', 'Open chapter list');
        }
    }

    function hidePopup() {
        if (player.popup) player.popup.classList.remove('visible');
        if (player.hoverSeg >= 0 && player.bar) {
            var node = player.bar.firstChild.children[player.hoverSeg];
            if (node) node.classList.remove('hover');
        }
        player.hoverSeg = -1;
    }

    /** Hover preview: the segment under the pointer grows and a popup shows the frame, chapter name and time. */
    function onSliderHover(e) {
        if (!player.segs.length || !player.data) return;
        var inner = player.bar.firstChild.getBoundingClientRect();
        if (inner.width <= 0) return;
        var ratio = clamp((e.clientX - inner.left) / inner.width, 0, 1);
        var d = player.data.DurationSeconds;
        var t = ratio * d;
        var idx = -1;
        for (var i = 0; i < player.segs.length; i++) {
            if (t >= player.segs[i].s && t <= player.segs[i].e) {
                idx = i;
                break;
            }
        }
        if (idx !== player.hoverSeg) {
            var nodes = player.bar.firstChild.children;
            if (player.hoverSeg >= 0 && nodes[player.hoverSeg]) nodes[player.hoverSeg].classList.remove('hover');
            if (idx >= 0 && nodes[idx]) nodes[idx].classList.add('hover');
            player.hoverSeg = idx;
        }
        var seg = idx >= 0 ? player.segs[idx] : null;
        var popup = player.popup;
        var thumb = popup.firstChild;
        var data = player.data;
        if (data.Trickplay) {
            paintTrickplay(thumb, data, t, 172, 97);
            thumb.classList.add('visible');
        } else if (data.CanClip || data.CanEditChapters) {
            thumb.classList.add('visible');
            if (!player.popupFrames) {
                player.popupFrames = new FrameLoader(function (src) {
                    thumb.style.backgroundImage = 'url("' + src + '")';
                });
            }
            clearTimeout(player.popupTimer);
            var at = t;
            player.popupTimer = setTimeout(function () {
                player.popupFrames.load(frameUrl(data, at, 352), 0);
            }, 60);
        } else {
            thumb.classList.remove('visible');
        }
        popup.children[1].textContent = seg && seg.ch ? seg.ch.Name : '';
        popup.children[2].textContent = formatTime(t, 0);
        var host = player.sliderHost.getBoundingClientRect();
        var half = 90;
        popup.style.left = clamp(e.clientX - host.left, half, Math.max(half, host.width - half)) + 'px';
        popup.classList.add('visible');
    }

    function bindSlider(slider) {
        injectStyles();
        player.slider = slider;
        var mdl = slider.closest('.mdl-slider-container') || slider.parentNode;
        var host = slider.closest('.sliderContainer') || mdl.parentNode;
        player.sliderHost = host;
        host.classList.add('clipper-slider-host');

        var bar = document.createElement('div');
        bar.className = 'clipper-segbar';
        bar.innerHTML = '<div class="clipper-segbar-inner"></div>';
        mdl.insertBefore(bar, mdl.firstChild);
        player.bar = bar;

        var popup = document.createElement('div');
        popup.className = 'clipper-chpop';
        popup.innerHTML = '<div class="clipper-chpop-thumb"></div><div class="clipper-chpop-title"></div><div class="clipper-chpop-time"></div>';
        host.appendChild(popup);
        player.popup = popup;

        slider.addEventListener('input', updatePlayerProgress);
        slider.addEventListener('change', updatePlayerProgress);
        host.addEventListener('pointermove', onSliderHover);
        host.addEventListener('pointerdown', onSliderHover);
        host.addEventListener('pointerleave', hidePopup);
        renderSegments();
        updatePlayerProgress();
    }

    function ensureChip(page) {
        var buttons = page.querySelector('.videoOsdBottom .buttons');
        if (!buttons) return;
        if (player.chip && buttons.contains(player.chip)) return;
        var chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'clipper-chip hide';
        chip.innerHTML = '<span class="material-icons bookmarks" aria-hidden="true"></span><span class="n"></span><span class="t"></span><span class="material-icons chevron_right" aria-hidden="true"></span>';
        chip.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            togglePanel();
        });
        var timeText = buttons.querySelector('.osdTimeText');
        if (timeText) buttons.insertBefore(chip, timeText);
        else buttons.appendChild(chip);
        player.chip = chip;
        updateChip();
    }

    function resetPlayer() {
        closePanel();
        player.data = null;
        player.src = null;
        player.slider = null;
        player.chip = null;
        player.segs = [];
        player.retries = 0;
        clearTimeout(player.fetchTimer);
        player.fetchTimer = null;
    }

    /** Called on DOM changes: hooks the chapter timeline into the player page and notices when the video changes. */
    function ensurePlayer() {
        var page = getOsdPage();
        if (!page || !document.body.contains(page)) {
            if (player.slider) resetPlayer();
            return;
        }
        var slider = page.querySelector('.osdPositionSlider');
        if (slider && slider !== player.slider) {
            player.data = null;
            bindSlider(slider);
            scheduleNowPlaying(300);
        }
        ensureChip(page);

        var video = playerVideo();
        var src = video ? (video.currentSrc || video.getAttribute('src') || '') : '';
        if (src && src !== player.src) {
            // A new video (or the next episode): look up what is playing once the server knows.
            player.src = src;
            player.retries = 0;
            if (player.data) {
                player.data = null;
                onPlayerData();
                closePanel();
            }
            scheduleNowPlaying(1200);
            setTimeout(function () {
                if (getOsdPage()) fetchNowPlaying();
            }, 6000);
        }
    }

    // ------------------------------------------------------------------ bootstrap

    var scheduled = false;
    function scheduleCheck() {
        if (scheduled) return;
        scheduled = true;
        requestAnimationFrame(function () {
            scheduled = false;
            ensureButton();
            ensurePlayer();
            var page = getOsdPage();
            if (!page || page.classList.contains('hide')) {
                if (activeModal) activeModal.close();
                closePanel();
            }
        });
    }

    function start() {
        new MutationObserver(scheduleCheck).observe(document.body, { childList: true, subtree: true });
        // Media events do not bubble, but a capturing listener on the document sees them.
        document.addEventListener('timeupdate', function (e) {
            if (e.target && e.target.classList && e.target.classList.contains('clipper-vp-video')) return;
            if (player.data) updatePlayerProgress();
        }, true);
        setInterval(function () {
            if (player.data && getOsdPage()) updatePlayerProgress();
        }, 1000);
        scheduleCheck();
    }

    if (document.body) start();
    else document.addEventListener('DOMContentLoaded', start);
})();
