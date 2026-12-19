/*
 * Clipper for Jellyfin - web client.
 *
 * Adds a "Create clip" button to the video player OSD. The button opens a dialog to pick the clip range
 * (starting around the current playback position), a title, the library to save to and the quality mode.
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
    var MIN_LENGTH = 0.5;
    var MAX_PREVIEW = 300;

    var statusCache = {};
    var activeDialog = null;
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

    function debounce(fn, wait) {
        var timer = null;
        var wrapped = function () {
            var args = arguments;
            clearTimeout(timer);
            timer = setTimeout(function () {
                fn.apply(null, args);
            }, wait);
        };
        wrapped.flush = function () {
            clearTimeout(timer);
            fn();
        };
        wrapped.cancel = function () {
            clearTimeout(timer);
        };
        return wrapped;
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

    // ------------------------------------------------------------------ styles

    function injectStyles() {
        if (document.getElementById('clipper-styles')) return;
        var css = [
            '.clipper-backdrop{position:fixed;inset:0;z-index:99999;background:rgba(0,0,0,.55);display:flex;align-items:center;justify-content:center;font-family:inherit;}',
            '.clipper-dialog{--clipper-accent:#00a4dc;box-sizing:border-box;width:min(760px,96vw);max-height:94vh;overflow:auto;background:#1c1c1f;color:#eee;border-radius:12px;box-shadow:0 20px 60px rgba(0,0,0,.6);padding:1.1em 1.3em 0;outline:none;font-size:15px;line-height:1.35;}',
            '.clipper-dialog *{box-sizing:border-box;}',
            '.clipper-header{display:flex;align-items:center;gap:.6em;margin-bottom:.2em;}',
            '.clipper-header h2{margin:0;font-size:1.25em;font-weight:600;flex:1;display:flex;align-items:center;gap:.4em;}',
            '.clipper-header .material-icons{font-size:1.2em;color:var(--clipper-accent);}',
            '.clipper-source{color:#aaa;font-size:.9em;margin:0 0 .9em;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}',
            '.clipper-iconbtn{background:none;border:0;color:#ccc;cursor:pointer;padding:.25em;border-radius:50%;line-height:0;}',
            '.clipper-iconbtn:hover,.clipper-iconbtn:focus-visible{background:rgba(255,255,255,.1);color:#fff;}',
            '.clipper-frames{display:grid;grid-template-columns:1fr 1fr;gap:.8em;margin-bottom:.9em;}',
            '.clipper-frame{position:relative;background:#000;border-radius:8px;overflow:hidden;aspect-ratio:16/9;max-height:30vh;}',
            '.clipper-frame img{width:100%;height:100%;object-fit:contain;display:block;transition:opacity .15s;}',
            '.clipper-frame.loading img{opacity:.45;}',
            '.clipper-frame-label{position:absolute;left:.45em;top:.45em;background:rgba(0,0,0,.7);padding:.1em .5em;border-radius:4px;font-size:.8em;font-variant-numeric:tabular-nums;}',
            '.clipper-preview{display:none;margin-bottom:.9em;border-radius:8px;overflow:hidden;background:#000;position:relative;}',
            '.clipper-preview.visible{display:block;}',
            '.clipper-preview video{width:100%;max-height:42vh;display:block;background:#000;}',
            '.clipper-preview .clipper-iconbtn{position:absolute;right:.4em;top:.4em;background:rgba(0,0,0,.6);z-index:1;}',
            '.clipper-timeline{position:relative;margin:.2em 0 .3em;padding-top:4px;user-select:none;-webkit-user-select:none;touch-action:none;}',
            '.clipper-track{position:relative;height:46px;background:#2b2b30;border-radius:6px;cursor:pointer;overflow:visible;}',
            '.clipper-ticks{position:absolute;inset:0;pointer-events:none;overflow:hidden;border-radius:6px;}',
            '.clipper-tick{position:absolute;top:0;bottom:0;width:1px;background:rgba(255,255,255,.08);}',
            '.clipper-tick.major{background:rgba(255,255,255,.18);}',
            '.clipper-ticklabels{position:relative;height:1.3em;font-size:.72em;color:#999;font-variant-numeric:tabular-nums;}',
            '.clipper-ticklabels span{position:absolute;transform:translateX(-50%);white-space:nowrap;top:.2em;}',
            '.clipper-range{position:absolute;top:0;bottom:0;background:rgba(0,164,220,.32);border-top:2px solid var(--clipper-accent);border-bottom:2px solid var(--clipper-accent);cursor:grab;}',
            '.clipper-range:active{cursor:grabbing;}',
            '.clipper-handle{position:absolute;top:-4px;bottom:-4px;width:14px;margin-left:-7px;background:var(--clipper-accent);border-radius:4px;cursor:ew-resize;z-index:2;outline:none;box-shadow:0 0 0 2px #1c1c1f;}',
            '.clipper-handle::after{content:"";position:absolute;left:5px;right:5px;top:30%;bottom:30%;border-left:2px solid rgba(255,255,255,.75);border-right:2px solid rgba(255,255,255,.75);}',
            '.clipper-handle:focus-visible{box-shadow:0 0 0 2px #1c1c1f,0 0 0 4px #fff;}',
            '.clipper-handle.offscreen{display:none;}',
            '.clipper-playhead{position:absolute;top:-6px;bottom:-6px;width:2px;margin-left:-1px;background:#ffb300;pointer-events:none;z-index:1;}',
            '.clipper-playhead::before{content:"";position:absolute;top:-2px;left:-5px;border:6px solid transparent;border-top-color:#ffb300;}',
            '.clipper-hover{position:absolute;bottom:calc(100% + 8px);transform:translateX(-50%);background:#000;color:#fff;font-size:.75em;padding:.15em .45em;border-radius:4px;pointer-events:none;white-space:nowrap;display:none;font-variant-numeric:tabular-nums;}',
            '.clipper-zoom{display:flex;align-items:center;gap:.4em;justify-content:flex-end;font-size:.8em;color:#aaa;margin-bottom:.15em;}',
            '.clipper-zoom .clipper-legend{flex:1;display:flex;gap:1em;}',
            '.clipper-zoom .clipper-legend i{display:inline-block;width:.7em;height:.7em;border-radius:2px;margin-right:.3em;vertical-align:-1px;}',
            '.clipper-zoom button{background:#2b2b30;border:0;color:#ddd;width:1.9em;height:1.9em;border-radius:50%;cursor:pointer;font-size:1em;line-height:1;}',
            '.clipper-zoom button:hover{background:#3a3a40;}',
            '.clipper-zoom button:disabled{opacity:.35;cursor:default;}',
            '.clipper-times{display:grid;grid-template-columns:1fr 1fr;gap:.6em 1em;margin:.7em 0 .2em;}',
            '.clipper-time label{display:block;font-size:.8em;color:#aaa;margin-bottom:.25em;}',
            '.clipper-time-row{display:flex;gap:.25em;align-items:center;flex-wrap:wrap;}',
            '.clipper-time-row input{width:7.2em;font-variant-numeric:tabular-nums;text-align:center;}',
            '.clipper-nudge{background:#2b2b30;border:0;color:#ddd;padding:.35em .45em;border-radius:5px;cursor:pointer;font-size:.8em;font-variant-numeric:tabular-nums;}',
            '.clipper-nudge:hover{background:#3a3a40;}',
            '.clipper-nudge .material-icons{font-size:1.25em;vertical-align:middle;}',
            '.clipper-summary{display:flex;align-items:center;gap:.8em;margin:.5em 0 .9em;font-size:.9em;color:#bbb;}',
            '.clipper-summary strong{color:#fff;font-variant-numeric:tabular-nums;}',
            '.clipper-summary .spacer{flex:1;}',
            '.clipper-summary .warn{color:#ff8a65;}',
            '.clipper-btn{background:#2b2b30;border:0;color:#eee;padding:.55em 1.1em;border-radius:6px;cursor:pointer;font-size:.95em;font-family:inherit;display:inline-flex;align-items:center;gap:.35em;}',
            '.clipper-btn:hover{background:#3a3a40;}',
            '.clipper-btn:disabled{opacity:.45;cursor:default;}',
            '.clipper-btn.primary{background:var(--clipper-accent);color:#fff;font-weight:600;}',
            '.clipper-btn.primary:hover{filter:brightness(1.1);}',
            '.clipper-btn .material-icons{font-size:1.15em;}',
            '.clipper-fields{display:grid;grid-template-columns:1fr 1fr;gap:.8em 1em;}',
            '.clipper-field.wide{grid-column:1/-1;}',
            '.clipper-field label{display:block;font-size:.8em;color:#aaa;margin-bottom:.3em;}',
            '.clipper-dialog input[type=text],.clipper-dialog select{width:100%;background:#2b2b30;color:#eee;border:1px solid #3a3a40;border-radius:6px;padding:.55em .6em;font-size:.95em;font-family:inherit;}',
            '.clipper-dialog .clipper-time-row input[type=text]{width:7.2em;}',
            '.clipper-dialog input[type=text]:focus,.clipper-dialog select:focus{outline:none;border-color:var(--clipper-accent);}',
            '.clipper-dialog input.invalid{border-color:#e53935;}',
            '.clipper-hint{font-size:.75em;color:#888;margin-top:.3em;word-break:break-all;}',
            '.clipper-error{display:none;background:rgba(229,57,53,.15);border:1px solid rgba(229,57,53,.5);color:#ffb4ab;border-radius:6px;padding:.5em .7em;margin-top:.9em;font-size:.9em;}',
            '.clipper-error.visible{display:block;}',
            '.clipper-footer{display:flex;justify-content:flex-end;gap:.6em;margin-top:.6em;align-items:center;position:sticky;bottom:0;z-index:3;background:#1c1c1f;padding:.7em 0 1em;}',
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
            '@media (max-width:600px){.clipper-dialog{padding:.9em .9em 0;font-size:14px;}.clipper-fields,.clipper-times{grid-template-columns:1fr;}.clipper-nudge.fine{display:none;}}'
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
        var video = document.querySelector('video.htmlvideoplayer') || document.querySelector('video');
        if (video && isFinite(video.currentTime) && video.currentTime > 0) {
            if (isNaN(shown) || Math.abs(video.currentTime - shown) < 2) {
                return video.currentTime;
            }
        }
        return shown;
    }

    function isPlaying() {
        var page = getOsdPage();
        var icon = page && page.querySelector('.btnPause .material-icons');
        if (icon) return icon.classList.contains('pause');
        var video = document.querySelector('video');
        return !!(video && !video.paused);
    }

    function togglePlayback() {
        var page = getOsdPage();
        var btn = page && page.querySelector('.btnPause');
        if (btn) {
            btn.click();
            return;
        }
        var video = document.querySelector('video');
        if (video) {
            if (video.paused) video.play();
            else video.pause();
        }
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
            openDialog();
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

    var scheduled = false;
    function scheduleCheck() {
        if (scheduled) return;
        scheduled = true;
        requestAnimationFrame(function () {
            scheduled = false;
            ensureButton();
            if (activeDialog && !getOsdPage()) {
                activeDialog.close();
            }
        });
    }

    // ------------------------------------------------------------------ dialog

    function openDialog() {
        if (activeDialog) return;
        injectStyles();
        var playhead = readPlayerPosition();
        var wasPlaying = isPlaying();
        if (wasPlaying) togglePlayback();
        activeDialog = new ClipDialog(playhead, wasPlaying);
    }

    function ClipDialog(playhead, wasPlaying) {
        var self = this;
        this.playheadFromPlayer = playhead;
        this.wasPlaying = wasPlaying;
        this.job = null;
        this.pollTimer = null;
        this.closed = false;

        var host = document.fullscreenElement || document.body;
        this.backdrop = document.createElement('div');
        this.backdrop.className = 'clipper-backdrop';
        this.backdrop.innerHTML =
            '<div class="clipper-dialog" role="dialog" aria-modal="true" aria-labelledby="clipperTitle" tabindex="-1">' +
            '<div class="clipper-header"><h2 id="clipperTitle"><span class="material-icons content_cut" aria-hidden="true"></span>Create clip</h2>' +
            '<button type="button" class="clipper-iconbtn" data-action="close" title="Close" aria-label="Close"><span class="material-icons close" aria-hidden="true"></span></button></div>' +
            '<div class="clipper-body"><div class="clipper-loading">Loading…</div></div>' +
            '</div>';
        host.appendChild(this.backdrop);
        this.dialog = this.backdrop.querySelector('.clipper-dialog');
        this.body = this.backdrop.querySelector('.clipper-body');

        // Keep the player's keyboard shortcuts and wheel-to-volume away from the dialog.
        ['keydown', 'keyup', 'keypress'].forEach(function (type) {
            self.backdrop.addEventListener(type, function (e) {
                if (type === 'keydown' && e.key === 'Escape') {
                    e.preventDefault();
                    self.close();
                }
                e.stopPropagation();
            });
        });
        this.backdrop.addEventListener('wheel', function (e) {
            e.stopPropagation();
        });
        this.backdrop.addEventListener('click', function (e) {
            e.stopPropagation();
            var action = e.target.closest && e.target.closest('[data-action]');
            if (action) self.onAction(action.getAttribute('data-action'), action);
        });

        this.onLocationChange = function () {
            if (window.location.hash.indexOf('/video') === -1) self.close();
        };
        window.addEventListener('hashchange', this.onLocationChange);
        window.addEventListener('popstate', this.onLocationChange);

        this.dialog.focus();

        request('GET', 'Clipper/Context').then(function (ctx) {
            if (!self.closed) self.render(ctx);
        }).catch(function (error) {
            if (self.closed) return;
            self.body.innerHTML = '<div class="clipper-error visible"></div><div class="clipper-footer"><button type="button" class="clipper-btn" data-action="close">Close</button></div>';
            self.body.querySelector('.clipper-error').textContent = error.message || 'Could not load clip information.';
        });
    }

    ClipDialog.prototype.render = function (ctx) {
        var self = this;
        this.ctx = ctx;
        var defaults = ctx.Defaults || {};
        this.maxLength = defaults.MaxLengthSeconds > 0 ? defaults.MaxLengthSeconds : Infinity;

        var playhead = isFinite(this.playheadFromPlayer) ? this.playheadFromPlayer : (ctx.PositionSeconds || 0);
        this.duration = ctx.DurationSeconds > 0 ? ctx.DurationSeconds : Math.max(playhead + 600, 600);
        this.playhead = clamp(playhead, 0, this.duration);

        var lead = defaults.LeadSeconds || 0;
        var length = Math.min(defaults.LengthSeconds || 30, this.maxLength);
        var start = clamp(this.playhead - lead, 0, this.duration);
        var end = Math.min(start + length, this.duration);
        if (end - start < length) start = Math.max(0, end - length);
        this.start = round1(start);
        this.end = round1(end);

        var zoom = 0;
        var wanted = Math.max(120, (this.end - this.start) * 3);
        while (zoom < ZOOM_LEVELS.length - 1 && ZOOM_LEVELS[zoom] < wanted) zoom++;
        this.zoomIndex = zoom;
        this.centerView((this.start + this.end) / 2);

        var targetOptions = (ctx.Targets || []).map(function (t) {
            return '<option value="' + escapeHtml(t.Id) + '">' + escapeHtml(t.Label) + '</option>';
        }).join('');

        var audioOptions = (ctx.AudioTracks || []).map(function (t) {
            return '<option value="' + t.Index + '">' + escapeHtml(t.Title) + '</option>';
        }).join('');
        if ((ctx.AudioTracks || []).length > 1) {
            audioOptions += '<option value="-1">All audio tracks</option>';
        }

        this.body.innerHTML =
            '<p class="clipper-source" title="' + escapeHtml(ctx.ItemName) + '">' + escapeHtml(ctx.ItemName) + '</p>' +
            '<div class="clipper-frames">' +
            '  <div class="clipper-frame" data-frame="start"><img alt="First frame of the clip"><span class="clipper-frame-label"></span></div>' +
            '  <div class="clipper-frame" data-frame="end"><img alt="Last frame of the clip"><span class="clipper-frame-label"></span></div>' +
            '</div>' +
            '<div class="clipper-preview"><button type="button" class="clipper-iconbtn" data-action="closepreview" title="Close preview" aria-label="Close preview"><span class="material-icons close" aria-hidden="true"></span></button><video controls playsinline preload="auto"></video></div>' +
            '<div class="clipper-zoom">' +
            '  <span class="clipper-legend"><span><i style="background:#ffb300"></i>Where you were</span><span><i style="background:#00a4dc"></i>Clip</span></span>' +
            '  <span class="clipper-zoomlabel"></span>' +
            '  <button type="button" data-action="zoomout" title="Zoom out" aria-label="Zoom out">−</button>' +
            '  <button type="button" data-action="zoomin" title="Zoom in" aria-label="Zoom in">+</button>' +
            '</div>' +
            '<div class="clipper-timeline">' +
            '  <div class="clipper-track">' +
            '    <div class="clipper-ticks"></div>' +
            '    <div class="clipper-range"></div>' +
            '    <div class="clipper-playhead"></div>' +
            '    <div class="clipper-handle" data-handle="start" tabindex="0" role="slider" aria-label="Clip start"></div>' +
            '    <div class="clipper-handle" data-handle="end" tabindex="0" role="slider" aria-label="Clip end"></div>' +
            '    <div class="clipper-hover"></div>' +
            '  </div>' +
            '  <div class="clipper-ticklabels"></div>' +
            '</div>' +
            '<div class="clipper-times">' +
            timeEditor('start', 'Start') +
            timeEditor('end', 'End') +
            '</div>' +
            '<div class="clipper-summary">Length <strong class="clipper-length"></strong><span class="clipper-lengthwarn warn"></span><span class="spacer"></span>' +
            '  <button type="button" class="clipper-btn" data-action="preview"><span class="material-icons play_arrow" aria-hidden="true"></span>Preview</button>' +
            '</div>' +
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

        var q = function (sel) {
            return self.body.querySelector(sel);
        };
        this.el = {
            track: q('.clipper-track'),
            ticks: q('.clipper-ticks'),
            tickLabels: q('.clipper-ticklabels'),
            range: q('.clipper-range'),
            playheadMarker: q('.clipper-playhead'),
            handleStart: q('[data-handle=start]'),
            handleEnd: q('[data-handle=end]'),
            hover: q('.clipper-hover'),
            zoomLabel: q('.clipper-zoomlabel'),
            zoomIn: q('[data-action=zoomin]'),
            zoomOut: q('[data-action=zoomout]'),
            startInput: q('#clipperStartInput'),
            endInput: q('#clipperEndInput'),
            length: q('.clipper-length'),
            lengthWarn: q('.clipper-lengthwarn'),
            frameStart: q('[data-frame=start]'),
            frameEnd: q('[data-frame=end]'),
            preview: q('.clipper-preview'),
            previewVideo: q('.clipper-preview video'),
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

        this.el.title.value = ctx.SuggestedTitle || '';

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
        }

        this.el.target.addEventListener('change', function () {
            storageSet('target', self.el.target.value);
            self.updateHints();
        });
        this.el.mode.addEventListener('change', function () {
            storageSet('mode', self.el.mode.value);
            self.updateHints();
        });

        this.bindTimeline();
        this.bindTimeInputs();

        this.updateFrames = debounce(function () {
            self.loadFrame(self.el.frameStart, self.start);
            self.loadFrame(self.el.frameEnd, Math.max(self.start, self.end - 0.1));
        }, 280);

        this.update();
        this.updateHints();
        this.updateFrames.flush();
    };

    function timeEditor(which, label) {
        var id = which === 'start' ? 'clipperStartInput' : 'clipperEndInput';
        return '<div class="clipper-time"><label for="' + id + '">' + label + '</label><div class="clipper-time-row">' +
            '<button type="button" class="clipper-nudge" data-action="nudge" data-which="' + which + '" data-delta="-1" title="1 second earlier">−1s</button>' +
            '<button type="button" class="clipper-nudge fine" data-action="nudge" data-which="' + which + '" data-delta="-0.1" title="0.1 second earlier">−.1</button>' +
            '<input type="text" id="' + id + '" inputmode="decimal" spellcheck="false" autocomplete="off">' +
            '<button type="button" class="clipper-nudge fine" data-action="nudge" data-which="' + which + '" data-delta="0.1" title="0.1 second later">+.1</button>' +
            '<button type="button" class="clipper-nudge" data-action="nudge" data-which="' + which + '" data-delta="1" title="1 second later">+1s</button>' +
            '<button type="button" class="clipper-nudge" data-action="toplayhead" data-which="' + which + '" title="Set to where you were watching"><span class="material-icons my_location" aria-hidden="true"></span></button>' +
            '</div></div>';
    }

    ClipDialog.prototype.viewLength = function () {
        return Math.min(ZOOM_LEVELS[this.zoomIndex], this.duration);
    };

    ClipDialog.prototype.centerView = function (center) {
        var len = this.viewLength();
        this.viewStart = clamp(center - len / 2, 0, Math.max(0, this.duration - len));
        this.viewEnd = this.viewStart + len;
    };

    /** Keeps the selection visible after it was changed from outside the timeline. */
    ClipDialog.prototype.revealSelection = function () {
        var len = this.viewLength();
        if (this.end - this.start > len) {
            while (this.zoomIndex < ZOOM_LEVELS.length - 1 && this.viewLength() < (this.end - this.start) * 1.2) this.zoomIndex++;
            this.centerView((this.start + this.end) / 2);
        } else if (this.start < this.viewStart || this.end > this.viewEnd) {
            this.centerView((this.start + this.end) / 2);
        }
    };

    ClipDialog.prototype.pct = function (t) {
        return ((t - this.viewStart) / (this.viewEnd - this.viewStart)) * 100;
    };

    ClipDialog.prototype.timeAt = function (clientX) {
        var rect = this.el.track.getBoundingClientRect();
        var ratio = clamp((clientX - rect.left) / rect.width, 0, 1);
        return round1(this.viewStart + ratio * (this.viewEnd - this.viewStart));
    };

    ClipDialog.prototype.setRange = function (start, end, anchor) {
        start = round1(clamp(start, 0, this.duration));
        end = round1(clamp(end, 0, this.duration));
        if (end - start < MIN_LENGTH) {
            if (anchor === 'end') start = Math.max(0, end - MIN_LENGTH);
            else end = Math.min(this.duration, start + MIN_LENGTH);
        }
        this.start = round1(start);
        this.end = round1(end);
    };

    ClipDialog.prototype.update = function () {
        var el = this.el;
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

        var phPct = this.pct(this.playhead);
        el.playheadMarker.style.left = phPct + '%';
        el.playheadMarker.style.display = phPct < 0 || phPct > 100 ? 'none' : '';

        if (document.activeElement !== el.startInput) el.startInput.value = formatTime(this.start);
        if (document.activeElement !== el.endInput) el.endInput.value = formatTime(this.end);
        el.startInput.classList.remove('invalid');
        el.endInput.classList.remove('invalid');

        var length = this.end - this.start;
        el.length.textContent = formatDuration(length);
        var tooLong = length > this.maxLength + 0.01;
        el.lengthWarn.textContent = tooLong ? 'Maximum is ' + formatDuration(this.maxLength) : '';
        el.create.disabled = tooLong || !(this.ctx.Targets || []).length || !!this.job;

        el.frameStart.querySelector('.clipper-frame-label').textContent = 'Start ' + formatTime(this.start);
        el.frameEnd.querySelector('.clipper-frame-label').textContent = 'End ' + formatTime(this.end);

        el.zoomLabel.textContent = 'Showing ' + formatSpan(this.viewLength() >= this.duration ? Infinity : ZOOM_LEVELS[this.zoomIndex]);
        el.zoomIn.disabled = this.zoomIndex === 0;
        el.zoomOut.disabled = this.viewLength() >= this.duration;

        this.renderTicks();
        if (this.updateFrames) this.updateFrames();
    };

    ClipDialog.prototype.renderTicks = function () {
        var span = this.viewEnd - this.viewStart;
        var width = this.el.track.clientWidth || 600;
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
        this.el.ticks.innerHTML = ticks;
        this.el.tickLabels.innerHTML = labels;
    };

    ClipDialog.prototype.bindTimeline = function () {
        var self = this;
        var el = this.el;
        var drag = null;

        el.track.addEventListener('pointerdown', function (e) {
            if (e.button !== 0) return;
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
                self.moveEdge(mode, t);
            }
            el.track.setPointerCapture(e.pointerId);
            (drag.mode === 'end' ? el.handleEnd : el.handleStart).focus({ preventScroll: true });
        });

        el.track.addEventListener('pointermove', function (e) {
            var t = self.timeAt(e.clientX);
            el.hover.style.display = 'block';
            el.hover.style.left = clamp(self.pct(t), 0, 100) + '%';
            el.hover.textContent = formatTime(t);
            if (!drag) return;
            if (drag.mode === 'range') {
                var start = clamp(t - drag.offset, 0, self.duration - drag.length);
                self.setRange(start, start + drag.length);
                self.update();
            } else {
                self.moveEdge(drag.mode, t);
            }
        });

        var endDrag = function () {
            if (drag) {
                drag = null;
                self.updateFrames.flush();
            }
        };
        el.track.addEventListener('pointerup', endDrag);
        el.track.addEventListener('pointercancel', endDrag);
        el.track.addEventListener('pointerleave', function () {
            el.hover.style.display = 'none';
        });

        [el.handleStart, el.handleEnd].forEach(function (handle) {
            handle.addEventListener('keydown', function (e) {
                var which = handle.getAttribute('data-handle');
                var step = e.shiftKey ? 1 : 0.1;
                var delta = 0;
                if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') delta = -step;
                else if (e.key === 'ArrowRight' || e.key === 'ArrowUp') delta = step;
                else if (e.key === 'PageDown') delta = -10;
                else if (e.key === 'PageUp') delta = 10;
                if (!delta) return;
                e.preventDefault();
                self.moveEdge(which, (which === 'start' ? self.start : self.end) + delta);
                self.revealSelection();
                self.update();
            });
        });
    };

    ClipDialog.prototype.moveEdge = function (which, t) {
        if (which === 'start') this.setRange(Math.min(t, this.end - MIN_LENGTH), this.end, 'end');
        else this.setRange(this.start, Math.max(t, this.start + MIN_LENGTH), 'start');
        this.update();
    };

    ClipDialog.prototype.bindTimeInputs = function () {
        var self = this;
        [['start', this.el.startInput], ['end', this.el.endInput]].forEach(function (pair) {
            var which = pair[0];
            var input = pair[1];
            var commit = function () {
                var t = parseTime(input.value);
                if (isNaN(t) || t > self.duration) {
                    input.classList.add('invalid');
                    return false;
                }
                self.moveEdge(which, t);
                self.revealSelection();
                self.update();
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
                input.classList.remove('invalid');
            });
        });
    };

    ClipDialog.prototype.loadFrame = function (container, seconds) {
        var img = container.querySelector('img');
        var src = mediaUrl('Clipper/Frame', {
            itemId: this.ctx.ItemId,
            mediaSourceId: this.ctx.MediaSourceId,
            seconds: seconds.toFixed(2),
            width: 480
        });
        if (img.getAttribute('src') === src) return;
        container.classList.add('loading');
        var done = function () {
            container.classList.remove('loading');
        };
        img.onload = done;
        img.onerror = done;
        img.src = src;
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

    ClipDialog.prototype.onAction = function (action, button) {
        var el = this.el;
        switch (action) {
            case 'close':
            case 'cancel':
                this.close();
                break;
            case 'zoomin':
                if (this.zoomIndex > 0) {
                    this.zoomIndex--;
                    this.centerView((this.start + this.end) / 2);
                    this.update();
                }
                break;
            case 'zoomout':
                if (this.viewLength() < this.duration) {
                    this.zoomIndex++;
                    this.centerView((this.start + this.end) / 2);
                    this.update();
                }
                break;
            case 'nudge': {
                var which = button.getAttribute('data-which');
                var delta = parseFloat(button.getAttribute('data-delta'));
                this.moveEdge(which, (which === 'start' ? this.start : this.end) + delta);
                this.revealSelection();
                this.update();
                break;
            }
            case 'toplayhead': {
                var w = button.getAttribute('data-which');
                if (w === 'start' && this.playhead >= this.end) {
                    var len = this.end - this.start;
                    this.setRange(this.playhead, this.playhead + len);
                } else if (w === 'end' && this.playhead <= this.start) {
                    var len2 = this.end - this.start;
                    this.setRange(this.playhead - len2, this.playhead, 'end');
                } else {
                    this.moveEdge(w, this.playhead);
                }
                this.revealSelection();
                this.update();
                break;
            }
            case 'preview':
                this.playPreview();
                break;
            case 'closepreview':
                this.stopPreview();
                break;
            case 'create':
                this.create();
                break;
            case 'canceljob':
                this.cancelJob();
                break;
        }
    };

    ClipDialog.prototype.playPreview = function () {
        var el = this.el;
        var end = Math.min(this.end, this.start + MAX_PREVIEW);
        var params = {
            itemId: this.ctx.ItemId,
            mediaSourceId: this.ctx.MediaSourceId,
            startSeconds: this.start.toFixed(2),
            endSeconds: end.toFixed(2)
        };
        if (el.audio && el.audio.value !== '') params.audioStreamIndex = el.audio.value;
        el.preview.classList.add('visible');
        this.body.querySelector('.clipper-frames').style.display = 'none';
        el.previewVideo.src = mediaUrl('Clipper/Preview', params);
        var playPromise = el.previewVideo.play();
        if (playPromise && playPromise.catch) playPromise.catch(function () { /* autoplay blocked; controls are shown */ });
        if (end < this.end) toast('Preview limited to the first ' + formatDuration(MAX_PREVIEW) + '.');
    };

    ClipDialog.prototype.stopPreview = function () {
        var video = this.el && this.el.previewVideo;
        if (!video) return;
        video.pause();
        video.removeAttribute('src');
        video.load();
        this.el.preview.classList.remove('visible');
        this.body.querySelector('.clipper-frames').style.display = '';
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
        this.stopPreview();

        var body = {
            ItemId: this.ctx.ItemId,
            MediaSourceId: this.ctx.MediaSourceId,
            StartSeconds: this.start,
            EndSeconds: this.end,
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
        var controls = this.body.querySelectorAll('input, select, .clipper-nudge, [data-action=preview], .clipper-zoom button');
        for (var i = 0; i < controls.length; i++) controls[i].disabled = disabled;
        this.el.track.style.pointerEvents = disabled ? 'none' : '';
        this.el.track.style.opacity = disabled ? '.6' : '';
    };

    ClipDialog.prototype.poll = function () {
        var self = this;
        clearTimeout(this.pollTimer);
        this.pollTimer = setTimeout(function () {
            if (!self.job) return;
            request('GET', 'Clipper/Jobs/' + self.job.Id).then(function (job) {
                self.job = job;
                if (self.closed) return;
                self.showProgress(job);
                if (job.State === 'Queued' || job.State === 'Running') self.poll();
                else self.finish(job);
            }).catch(function () {
                if (!self.closed) self.poll();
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
        el.create.disabled = false;
        el.cancel.textContent = 'Cancel';
        el.cancel.setAttribute('data-action', 'cancel');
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

    ClipDialog.prototype.close = function () {
        if (this.closed) return;
        this.closed = true;
        clearTimeout(this.pollTimer);
        if (this.updateFrames) this.updateFrames.cancel();
        this.stopPreview();
        window.removeEventListener('hashchange', this.onLocationChange);
        window.removeEventListener('popstate', this.onLocationChange);
        this.backdrop.remove();
        activeDialog = null;

        // A clip that is still being made keeps going; tell the user when it is done.
        if (this.job && (this.job.State === 'Queued' || this.job.State === 'Running')) {
            watchInBackground(this.job);
        }

        if (this.wasPlaying && getOsdPage() && !isPlaying()) togglePlayback();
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

    // ------------------------------------------------------------------ bootstrap

    function start() {
        new MutationObserver(scheduleCheck).observe(document.body, { childList: true, subtree: true });
        scheduleCheck();
    }

    if (document.body) start();
    else document.addEventListener('DOMContentLoaded', start);
})();
