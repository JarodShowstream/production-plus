<?php
/**
 * Plugin Name: Interpret+ Sign-in Helper
 * Description: Holds the Zoom Client Secret and Azure Speech key for Interpret+, so the app never stores them. Only Zoom accounts on the allowed list get answers.
 * Version: 1.0.2
 * Author: Showstream
 * Requires PHP: 7.4
 * License: Proprietary
 *
 * Routes (POST, JSON) under /wp-json/interpretplus/v1:
 *   /zoom/token    {code, redirect_uri?}        -> {access_token, refresh_token, expires_in, email}
 *   /zoom/refresh  {refresh_token}               -> same
 *   /zoom/join     {meeting_number} + Zoom token -> {sdk_key, signature, obf_token, obf_error}
 *   /azure/token   Zoom token                    -> {token, region, expires_in}
 *   /health (GET)                                -> {ok, zoom, azure, allowed}
 *   /presets (GET) + Zoom token                  -> {presets:[{name, updated, by}]}
 *   /presets/{name} GET | POST {data} | DELETE    -> a show preset (glossary etc.) shared by every laptop
 *   /zoom/login (GET) ?state=…                   -> redirect to Zoom's sign-in page (back to localhost:9094)
 * "Zoom token" = the caller's Zoom access token, sent as "Authorization: Bearer …" or, because
 * some hosts strip that header, as "X-Zoom-Token: …" or {"access_token": …} in the body.
 */

if (!defined('ABSPATH')) exit;

const IPH_OPT = 'interpretplus_helper';
const IPH_NS = 'interpretplus/v1';
const IPH_REDIRECT = 'http://localhost:9094/zoom/callback';

function iph_opt($k) { $o = get_option(IPH_OPT, []); return isset($o[$k]) ? trim((string)$o[$k]) : ''; }
function iph_allowed() {
    return array_values(array_filter(array_map('trim', explode(',', strtolower(str_replace(["\n", "\r", ';', ' '], ',', iph_opt('allowed_emails')))))));
}
function iph_err($status, $msg) { return new WP_REST_Response(['error' => $msg], $status); }
function iph_ok($body) { $r = new WP_REST_Response($body, 200); $r->header('Cache-Control', 'no-store'); return $r; }

// ---------- sign-in log and Azure usage ----------

const IPH_LOG = 'interpretplus_helper_log';
const IPH_AZ = 'interpretplus_helper_azure';
const IPH_PRESETS = 'interpretplus_helper_presets';
const IPH_AZ_PASS_MIN = 9; // each Azure pass lasts ~10 min; Interpret+ asks for a new one every 9 min while Cloud runs

function iph_log($email, $what) {
    $log = get_option(IPH_LOG, []);
    if (!is_array($log)) $log = [];
    array_unshift($log, ['t' => time(), 'email' => (string)$email, 'what' => $what]);
    update_option(IPH_LOG, array_slice($log, 0, 300), false);
}

function iph_az_usage() {
    $u = get_option(IPH_AZ, []);
    $m = gmdate('Y-m');
    if (!is_array($u) || ($u['month'] ?? '') !== $m) $u = ['month' => $m, 'passes' => 0];
    return $u;
}
function iph_az_hours($u) { return round($u['passes'] * IPH_AZ_PASS_MIN / 60, 1); }

// ---------- Zoom ----------

function iph_zoom_oauth($params) {
    $r = wp_remote_post('https://zoom.us/oauth/token?' . http_build_query($params), [
        'timeout' => 15,
        'headers' => ['Authorization' => 'Basic ' . base64_encode(iph_opt('zoom_client_id') . ':' . iph_opt('zoom_client_secret'))],
    ]);
    if (is_wp_error($r)) throw new Exception('Could not reach Zoom: ' . $r->get_error_message(), 502);
    $j = json_decode(wp_remote_retrieve_body($r), true) ?: [];
    if (wp_remote_retrieve_response_code($r) !== 200) throw new Exception($j['reason'] ?? $j['error'] ?? 'Zoom sign-in failed', 400);
    return $j;
}

function iph_email_of($token) {
    $key = 'iph_who_' . md5($token);
    $cached = get_transient($key);
    if ($cached !== false) return $cached;
    $r = wp_remote_get('https://api.zoom.us/v2/users/me', ['timeout' => 15, 'headers' => ['Authorization' => 'Bearer ' . $token]]);
    if (is_wp_error($r) || wp_remote_retrieve_response_code($r) !== 200) throw new Exception('Zoom sign-in expired', 401);
    $j = json_decode(wp_remote_retrieve_body($r), true) ?: [];
    $email = strtolower($j['email'] ?? '');
    set_transient($key, $email, 5 * MINUTE_IN_SECONDS);
    return $email;
}

function iph_caller_token(WP_REST_Request $req) {
    $h = $req->get_header('authorization');
    if (!$h && isset($_SERVER['REDIRECT_HTTP_AUTHORIZATION'])) $h = $_SERVER['REDIRECT_HTTP_AUTHORIZATION'];
    if ($h && stripos($h, 'Bearer ') === 0) return trim(substr($h, 7));
    if ($x = $req->get_header('x_zoom_token')) return trim($x);
    $p = $req->get_json_params();
    return is_array($p) && !empty($p['access_token']) ? trim($p['access_token']) : '';
}

function iph_require_allowed(WP_REST_Request $req) {
    $token = iph_caller_token($req);
    if (!$token) throw new Exception('Sign in with Zoom first', 401);
    $email = iph_email_of($token);
    if (!in_array($email, iph_allowed(), true)) throw new Exception("$email isn't allowed to use Interpret+", 403);
    $req->set_param('_iph_email', $email);
    return $token;
}

function iph_b64url($s) { return rtrim(strtr(base64_encode($s), '+/', '-_'), '='); }

function iph_sdk_signature($mn) {
    $iat = time() - 30; $exp = $iat + 2 * 3600; $id = iph_opt('zoom_client_id');
    $h = iph_b64url(json_encode(['alg' => 'HS256', 'typ' => 'JWT']));
    $p = iph_b64url(json_encode(['appKey' => $id, 'sdkKey' => $id, 'mn' => (string)$mn, 'role' => 0, 'iat' => $iat, 'exp' => $exp, 'tokenExp' => $exp]));
    return "$h.$p." . iph_b64url(hash_hmac('sha256', "$h.$p", iph_opt('zoom_client_secret'), true));
}

// ---------- routes ----------

function iph_wrap($fn) {
    return function (WP_REST_Request $req) use ($fn) {
        try { return $fn($req); }
        catch (Exception $e) { $c = (int)$e->getCode(); return iph_err($c >= 400 && $c < 600 ? $c : 500, $e->getMessage()); }
    };
}

function iph_tokens(WP_REST_Request $req, $grant) {
    if (!iph_opt('zoom_client_id') || !iph_opt('zoom_client_secret')) return iph_err(503, 'The helper has no Zoom app set up yet');
    $b = $req->get_json_params() ?: [];
    $t = $grant === 'code'
        ? iph_zoom_oauth(['grant_type' => 'authorization_code', 'code' => $b['code'] ?? '', 'redirect_uri' => $b['redirect_uri'] ?? IPH_REDIRECT])
        : iph_zoom_oauth(['grant_type' => 'refresh_token', 'refresh_token' => $b['refresh_token'] ?? '']);
    $email = iph_email_of($t['access_token']);
    if (!in_array($email, iph_allowed(), true)) { iph_log($email, 'refused (not on the allowed list)'); return iph_err(403, "$email isn't allowed to use Interpret+. Ask the owner to add it."); }
    iph_log($email, $grant === 'code' ? 'signed in' : 'opened Interpret+');
    return iph_ok(['access_token' => $t['access_token'], 'refresh_token' => $t['refresh_token'] ?? '', 'expires_in' => $t['expires_in'] ?? 3600, 'email' => $email]);
}

add_action('rest_api_init', function () {
    $open = '__return_true'; // every route checks the caller's Zoom sign-in itself
    register_rest_route(IPH_NS, '/health', ['methods' => 'GET', 'permission_callback' => $open, 'callback' => function () {
        return iph_ok(['ok' => true, 'zoom' => iph_opt('zoom_client_id') !== '' && iph_opt('zoom_client_secret') !== '',
            'azure' => iph_opt('azure_key') !== '' && iph_opt('azure_region') !== '', 'allowed' => count(iph_allowed())]);
    }]);
    register_rest_route(IPH_NS, '/zoom/login', ['methods' => 'GET', 'permission_callback' => $open, 'callback' => function (WP_REST_Request $req) {
        if (!iph_opt('zoom_client_id')) return iph_err(503, 'The helper has no Zoom app set up yet');
        $url = 'https://zoom.us/oauth/authorize?' . http_build_query(['response_type' => 'code', 'client_id' => iph_opt('zoom_client_id'),
            'redirect_uri' => IPH_REDIRECT, 'state' => substr(preg_replace('/[^A-Za-z0-9_-]/', '', (string)$req->get_param('state')), 0, 64)]);
        $r = new WP_REST_Response(null, 302); $r->header('Location', $url); $r->header('Cache-Control', 'no-store');
        return $r;
    }]);
    register_rest_route(IPH_NS, '/zoom/token', ['methods' => 'POST', 'permission_callback' => $open,
        'callback' => iph_wrap(function ($r) { return iph_tokens($r, 'code'); })]);
    register_rest_route(IPH_NS, '/zoom/refresh', ['methods' => 'POST', 'permission_callback' => $open,
        'callback' => iph_wrap(function ($r) { return iph_tokens($r, 'refresh'); })]);
    register_rest_route(IPH_NS, '/zoom/join', ['methods' => 'POST', 'permission_callback' => $open, 'callback' => iph_wrap(function ($req) {
        $token = iph_require_allowed($req);
        $b = $req->get_json_params() ?: [];
        $mn = preg_replace('/\D/', '', (string)($b['meeting_number'] ?? ''));
        if ($mn === '') return iph_err(400, 'meeting_number missing');
        iph_log($req->get_param('_iph_email'), "join pass for meeting $mn");
        // On Behalf Of token: lets Interpret+ join meetings hosted on other accounts while this user is present
        $r = wp_remote_get("https://api.zoom.us/v2/users/me/token?type=onbehalf&meeting_id=$mn", ['timeout' => 15, 'headers' => ['Authorization' => 'Bearer ' . $token]]);
        $ok = !is_wp_error($r) && wp_remote_retrieve_response_code($r) === 200;
        $j = is_wp_error($r) ? [] : (json_decode(wp_remote_retrieve_body($r), true) ?: []);
        return iph_ok(['sdk_key' => iph_opt('zoom_client_id'), 'signature' => iph_sdk_signature($mn),
            'obf_token' => $ok ? ($j['token'] ?? null) : null,
            'obf_error' => $ok ? null : ($j['message'] ?? (is_wp_error($r) ? $r->get_error_message() : 'HTTP ' . wp_remote_retrieve_response_code($r)))]);
    })]);
    register_rest_route(IPH_NS, '/azure/token', ['methods' => 'POST', 'permission_callback' => $open, 'callback' => iph_wrap(function ($req) {
        iph_require_allowed($req);
        $key = iph_opt('azure_key'); $region = preg_replace('/[^a-z0-9]/', '', strtolower(iph_opt('azure_region')));
        if ($key === '' || $region === '') return iph_err(404, "Azure isn't set up in the helper yet");
        $u = iph_az_usage(); $capRaw = iph_opt('azure_hours_cap'); $cap = $capRaw === '' ? 20.0 : (float)$capRaw; // 20 h until set
        if ($cap > 0 && iph_az_hours($u) >= $cap) return iph_err(429, "This month's Cloud limit ($cap h) is used up. Use Local, or raise the limit in WordPress, Settings, Interpret+ Helper.");
        $r = wp_remote_post("https://$region.api.cognitive.microsoft.com/sts/v1.0/issueToken", ['timeout' => 15, 'headers' => ['Ocp-Apim-Subscription-Key' => $key], 'body' => '']);
        if (is_wp_error($r) || wp_remote_retrieve_response_code($r) !== 200) return iph_err(502, 'Azure refused the key');
        if ($u['passes'] % 7 === 0) iph_log($req->get_param('_iph_email'), 'Cloud (Azure) in use');
        $u['passes']++; update_option(IPH_AZ, $u, false);
        return iph_ok(['token' => wp_remote_retrieve_body($r), 'region' => $region, 'expires_in' => 540,
            'month_hours' => iph_az_hours($u), 'cap_hours' => $cap]);
    })]);

    // show presets: glossary and channel settings per client, the same on every laptop
    register_rest_route(IPH_NS, '/presets', ['methods' => 'GET', 'permission_callback' => $open, 'callback' => iph_wrap(function ($req) {
        iph_require_allowed($req);
        $all = get_option(IPH_PRESETS, []); $list = [];
        foreach ((is_array($all) ? $all : []) as $n => $p) $list[] = ['name' => (string)$n, 'updated' => $p['updated'] ?? 0, 'by' => $p['by'] ?? ''];
        usort($list, function ($a, $b) { return strcasecmp($a['name'], $b['name']); });
        return iph_ok(['presets' => $list]);
    })]);
    register_rest_route(IPH_NS, '/presets/(?P<name>[^/]{1,120})', ['methods' => 'GET, POST, DELETE', 'permission_callback' => $open, 'callback' => iph_wrap(function ($req) {
        iph_require_allowed($req);
        $n = trim(sanitize_text_field(urldecode($req['name'])));
        if ($n === '') return iph_err(400, 'Preset name missing');
        $all = get_option(IPH_PRESETS, []); if (!is_array($all)) $all = [];
        $m = $req->get_method();
        if ($m === 'GET') return isset($all[$n]) ? iph_ok(['name' => $n] + $all[$n]) : iph_err(404, "No preset called $n");
        if ($m === 'DELETE') { unset($all[$n]); update_option(IPH_PRESETS, $all, false); iph_log($req->get_param('_iph_email'), "deleted preset $n"); return iph_ok(['ok' => true]); }
        $b = $req->get_json_params() ?: [];
        $data = isset($b['data']) && is_array($b['data']) ? $b['data'] : [];
        if (strlen(wp_json_encode($data)) > 65536) return iph_err(413, 'Preset too large');
        $all[$n] = ['data' => $data, 'updated' => time(), 'by' => $req->get_param('_iph_email')];
        update_option(IPH_PRESETS, $all, false);
        iph_log($req->get_param('_iph_email'), "saved preset $n");
        return iph_ok(['ok' => true]);
    })]);
});

// ---------- settings page (Settings → Interpret+ Helper) ----------

add_action('admin_menu', function () {
    add_options_page('Interpret+ Helper', 'Interpret+ Helper', 'manage_options', 'interpretplus-helper', 'iph_settings_page');
});

function iph_settings_page() {
    if (!current_user_can('manage_options')) return;
    $o = get_option(IPH_OPT, []);
    if (isset($_POST['iph_save']) && check_admin_referer('iph_save')) {
        $o['zoom_client_id'] = sanitize_text_field(wp_unslash($_POST['zoom_client_id'] ?? ''));
        $o['allowed_emails'] = sanitize_textarea_field(wp_unslash($_POST['allowed_emails'] ?? ''));
        $o['azure_region'] = sanitize_text_field(wp_unslash($_POST['azure_region'] ?? ''));
        $o['azure_hours_cap'] = (string)max(0, (float)($_POST['azure_hours_cap'] ?? 0));
        // secrets: a blank box keeps the saved value; tick "clear" to remove it
        foreach (['zoom_client_secret', 'azure_key'] as $k) {
            $v = trim(wp_unslash($_POST[$k] ?? ''));
            if ($v !== '') $o[$k] = $v;
            if (!empty($_POST[$k . '_clear'])) $o[$k] = '';
        }
        update_option(IPH_OPT, $o, false);
        echo '<div class="notice notice-success"><p>Saved.</p></div>';
    }
    $url = rest_url(IPH_NS);
    $has = function ($k) use ($o) { return !empty($o[$k]) ? '<em>saved — leave blank to keep</em>' : '<em>not set</em>'; };
    ?>
    <div class="wrap">
      <h1>Interpret+ Sign-in Helper</h1>
      <p>Put this address into Interpret+ (Settings → Sign-in helper):<br><code><?php echo esc_html($url); ?></code>
         &nbsp;<a href="<?php echo esc_url($url . '/health'); ?>" target="_blank">check it</a></p>
      <form method="post">
        <?php wp_nonce_field('iph_save'); ?>
        <table class="form-table">
          <tr><th>Zoom Client ID</th><td><input name="zoom_client_id" class="regular-text" value="<?php echo esc_attr($o['zoom_client_id'] ?? ''); ?>"></td></tr>
          <tr><th>Zoom Client Secret</th><td><input name="zoom_client_secret" type="password" class="regular-text" autocomplete="new-password" value=""> <?php echo $has('zoom_client_secret'); ?>
            <label><input type="checkbox" name="zoom_client_secret_clear"> clear</label></td></tr>
          <tr><th>Allowed Zoom emails</th><td><textarea name="allowed_emails" rows="4" class="large-text"><?php echo esc_textarea($o['allowed_emails'] ?? ''); ?></textarea>
            <p class="description">One per line or comma-separated. Only these Zoom accounts can use Interpret+.</p></td></tr>
          <tr><th>Azure Speech key</th><td><input name="azure_key" type="password" class="regular-text" autocomplete="new-password" value=""> <?php echo $has('azure_key'); ?>
            <label><input type="checkbox" name="azure_key_clear"> clear</label></td></tr>
          <tr><th>Cloud limit per month</th><td><input name="azure_hours_cap" type="number" min="0" step="1" class="small-text" value="<?php echo esc_attr($o['azure_hours_cap'] ?? '20'); ?>"> hours
            <p class="description">0 = no limit. Used this month: about <?php echo esc_html(iph_az_hours(iph_az_usage())); ?> h. Resets on the 1st (UTC).</p></td></tr>
          <tr><th>Azure region</th><td><input name="azure_region" class="regular-text" placeholder="canadacentral" value="<?php echo esc_attr($o['azure_region'] ?? ''); ?>"></td></tr>
        </table>
        <p>Zoom app redirect URL: <code><?php echo esc_html(IPH_REDIRECT); ?></code></p>
        <?php submit_button('Save', 'primary', 'iph_save'); ?>
      </form>

      <h2>Show presets</h2>
      <?php $all = get_option(IPH_PRESETS, []); if (empty($all)) { echo '<p>None yet. Save one from Interpret+.</p>'; } else { ?>
      <table class="widefat striped" style="max-width:700px"><thead><tr><th>Preset</th><th>Saved</th><th>By</th></tr></thead><tbody>
      <?php foreach ($all as $n => $p) echo '<tr><td>' . esc_html($n) . '</td><td>' . esc_html(wp_date('Y-m-d H:i', $p['updated'] ?? 0)) . '</td><td>' . esc_html($p['by'] ?? '') . '</td></tr>'; ?>
      </tbody></table><?php } ?>

      <h2>Sign-in log</h2>
      <?php $log = get_option(IPH_LOG, []); if (empty($log)) { echo '<p>Nothing yet.</p>'; } else { ?>
      <table class="widefat striped" style="max-width:700px"><thead><tr><th>When</th><th>Zoom account</th><th>What</th></tr></thead><tbody>
      <?php foreach (array_slice($log, 0, 100) as $e) echo '<tr><td>' . esc_html(wp_date('Y-m-d H:i', $e['t'])) . '</td><td>' . esc_html($e['email']) . '</td><td>' . esc_html($e['what']) . '</td></tr>'; ?>
      </tbody></table><?php } ?>
    </div>
    <?php
}
