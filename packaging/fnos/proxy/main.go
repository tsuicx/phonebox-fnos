// phonebox-proxy: a password-protected front door for the PhoneBox agent's settings page.
//
// The agent's settings server listens on 127.0.0.1:8765 only and refuses any request whose Host header is not
// 127.0.0.1/localhost (RequestGate.cs). That is right for a desktop, wrong for a NAS: the browser that opens the
// fnOS app runs on another machine, so it can never reach 127.0.0.1:8765.
//
// This proxy listens on the LAN, checks a password, then forwards to 127.0.0.1:8765 with Host and Origin rewritten
// to what the agent expects. It also drops X-Frame-Options so the fnOS desktop can show the page in an iframe.
//
// Security note: the settings page can run commands (command widgets, shortcuts), so the password is the only thing
// between the LAN and code execution on the NAS. It refuses to start without one.
package main

import (
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"flag"
	"log"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"strings"
	"time"
)

const cookieName = "phonebox_session"

type config struct {
	target    *url.URL
	password  string
	sessionID string
}

func main() {
	listen := flag.String("listen", ":8790", "address to listen on")
	target := flag.String("target", "127.0.0.1:8765", "the agent's settings address")
	passwordFile := flag.String("password-file", "", "file holding the password (empty = refuse to start)")
	flag.Parse()

	if *passwordFile == "" {
		log.Fatal("no -password-file: refusing to expose the settings page without a password")
	}
	password := readPassword(*passwordFile)
	if password == "" {
		log.Fatalf("password file %s is empty: refusing to start", *passwordFile)
	}

	u, err := url.Parse("http://" + *target)
	if err != nil {
		log.Fatalf("bad -target: %v", err)
	}
	sum := sha256.Sum256([]byte(password))
	c := &config{target: u, password: password, sessionID: hex.EncodeToString(sum[:])}

	proxy := httputil.NewSingleHostReverseProxy(u)
	proxy.FlushInterval = -1 // never buffer: the panel's live stream is server-sent events
	inner := proxy.Director
	proxy.Director = func(r *http.Request) {
		inner(r)
		// What the agent checks: Host must be 127.0.0.1/localhost, Origin must be its own.
		r.Host = u.Host
		if r.Header.Get("Origin") != "" {
			r.Header.Set("Origin", "http://"+u.Host)
		}
		if r.Header.Get("Referer") != "" {
			r.Header.Set("Referer", "http://"+u.Host+"/")
		}
		// A page framed by the fnOS desktop is cross-site to the parent, not same-site inside itself; the agent's
		// BrowserGuard only cares about requests the page itself makes, and those stay same-origin. Nothing to fix here.
	}
	proxy.ModifyResponse = func(resp *http.Response) error {
		resp.Header.Del("X-Frame-Options")      // the agent denies framing; the fnOS desktop frames apps
		resp.Header.Del("Content-Security-Policy") // same reason, when a future version adds one
		return nil
	}
	proxy.ErrorHandler = func(w http.ResponseWriter, r *http.Request, err error) {
		log.Printf("proxy error for %s %s: %v", r.Method, r.URL.Path, err)
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		w.WriteHeader(http.StatusBadGateway)
		_, _ = w.Write([]byte(`<!doctype html><meta charset="utf-8"><title>PhoneBox</title>
<body style="font:15px/1.6 system-ui,sans-serif;background:#14161a;color:#e6e8ec;padding:2rem">
<h2>PhoneBox 没有在运行</h2>
<p>反代连不上 127.0.0.1:` + u.Port() + `。请在飞牛应用中心把 PhoneBox 停止再启动，然后刷新本页。</p>
<p style="color:#9aa3af">日志：应用数据目录下的 <code>phonebox.log</code>。</p></body>`))
	}

	mux := http.NewServeMux()
	mux.HandleFunc("/healthz", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/plain")
		_, _ = w.Write([]byte("ok\n"))
	})
	mux.Handle("/", c.auth(proxy))

	srv := &http.Server{
		Addr:              *listen,
		Handler:           mux,
		ReadHeaderTimeout: 15 * time.Second,
		// No WriteTimeout: the live stream stays open for as long as the page is.
	}
	log.Printf("phonebox-proxy listening on %s -> %s", *listen, u)
	log.Fatal(srv.ListenAndServe())
}

// readPassword trims the file's whitespace so an editor's trailing newline does not become part of the password.
func readPassword(path string) string {
	b, err := os.ReadFile(path)
	if err != nil {
		log.Fatalf("cannot read %s: %v", path, err)
	}
	return strings.TrimSpace(string(b))
}

func (c *config) auth(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// 1. A link with ?pw=… signs the browser in once and leaves a cookie; the URL is not the usual way in,
		//    it is what the app's own "Open in browser" hint uses.
		if given, ok := r.URL.Query()["pw"]; ok && len(given) > 0 && sameSecret(given[0], c.password) {
			http.SetCookie(w, &http.Cookie{
				Name: cookieName, Value: c.sessionID, Path: "/", HttpOnly: true, SameSite: http.SameSiteLaxMode,
			})
			q := r.URL.Query()
			q.Del("pw")
			clean := *r.URL
			clean.RawQuery = q.Encode()
			http.Redirect(w, r, clean.String(), http.StatusSeeOther)
			return
		}
		// 2. The cookie the page itself sets.
		if cookie, err := r.Cookie(cookieName); err == nil && sameSecret(cookie.Value, c.sessionID) {
			next.ServeHTTP(w, r)
			return
		}
		// 3. HTTP Basic, so curl and scripts can talk to it too.
		if user, pass, ok := r.BasicAuth(); ok && sameSecret(pass, c.password) {
			_ = user
			next.ServeHTTP(w, r)
			return
		}
		w.Header().Set("WWW-Authenticate", `Basic realm="PhoneBox", charset="UTF-8"`)
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		w.WriteHeader(http.StatusUnauthorized)
		_, _ = w.Write([]byte(`<!doctype html><meta charset="utf-8"><title>PhoneBox</title>
<body style="font:15px/1.6 system-ui,sans-serif;background:#14161a;color:#e6e8ec;padding:2rem">
<h2>PhoneBox 设置页</h2>
<p>这个页面有密码。在浏览器地址栏打开 <code>http://&lt;NAS地址&gt;:8790/?pw=&lt;密码&gt;</code>，或直接刷新并输入用户名密码（用户名随意）。</p>
<p style="color:#9aa3af">密码保存在应用数据目录的 <code>proxy-password</code> 文件里，改完重启应用生效。</p></body>`))
	})
}

func sameSecret(a, b string) bool {
	return subtle.ConstantTimeCompare([]byte(a), []byte(b)) == 1
}
