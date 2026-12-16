use serde_json::{json, Value};
use std::ffi::{c_char, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};

pub type CallResult = Result<Value, String>;

pub fn arg_str<'a>(a: &'a Value, key: &str) -> Result<&'a str, String> {
    a.get(key)
        .and_then(Value::as_str)
        .ok_or_else(|| format!("missing argument '{key}'"))
}

pub fn arg_bool(a: &Value, key: &str, default: bool) -> bool {
    a.get(key).and_then(Value::as_bool).unwrap_or(default)
}

pub fn arg_u64(a: &Value, key: &str, default: u64) -> u64 {
    a.get(key).and_then(Value::as_u64).unwrap_or(default)
}

pub fn arg_strs(a: &Value, key: &str) -> Vec<String> {
    a.get(key)
        .and_then(Value::as_array)
        .map(|v| v.iter().filter_map(|x| x.as_str().map(String::from)).collect())
        .unwrap_or_default()
}

pub fn dispatch(method: &str, a: &Value) -> CallResult {
    match method {
        "core.version" => Ok(json!(env!("CARGO_PKG_VERSION"))),
        "fs.list_dir" => crate::fsops::list_dir(a),
        "files.index" => crate::fuzzy::index(a),
        "files.query" => crate::fuzzy::query(a),
        "search.text" => crate::search::text(a),
        "git.status" => crate::git::status(a),
        "git.log" => crate::git::log(a),
        "git.refs" => crate::git::refs(a),
        "git.commit_files" => crate::git::commit_files(a),
        "git.run" => crate::git::run(a),
        "syntax.detect" => crate::highlight::detect(a),
        "theme.catalog" => crate::theme::catalog(a),
        "theme.load" => crate::theme::load(a),
        "vsix.install" => crate::vsix::install(a),
        "vsix.repair" => crate::vsix::repair(a),
        "rpc.start" => crate::rpc::start(a),
        "rpc.connect" => crate::rpc::connect(a),
        "rpc.send" => crate::rpc::send(a),
        "rpc.stop" => crate::rpc::stop(a),
        "env.login" => crate::rpc::login_env(a),
        "alliance.identity" => crate::alliance::identity(a),
        "alliance.listen" => crate::alliance::listen(a),
        "alliance.unlisten" => crate::alliance::unlisten(a),
        "alliance.connect" => crate::alliance::connect(a),
        "alliance.allow" => crate::alliance::allow(a),
        "alliance.close" => crate::alliance::close(a),
        "update.offer" => crate::update::offer(a),
        "jsonc.parse" => crate::jsonc::parse(crate::ffi::arg_str(a, "text")?),
        _ => Err(format!("unknown method '{method}'")),
    }
}

/// Calls a core method. Both arguments are NUL-terminated UTF-8; `args` is a
/// JSON object. The reply is `{"ok": value}` or `{"err": "message"}` and must
/// be released with `utopia_free_string`.
///
/// # Safety
/// `method` and `args` must be valid NUL-terminated strings.
#[no_mangle]
pub unsafe extern "C" fn utopia_call(method: *const c_char, args: *const c_char) -> *mut c_char {
    let reply = if method.is_null() || args.is_null() {
        json!({"err": "null argument"})
    } else {
        let method = CStr::from_ptr(method).to_string_lossy().into_owned();
        let args = CStr::from_ptr(args).to_string_lossy().into_owned();
        let result = catch_unwind(AssertUnwindSafe(|| {
            let a: Value =
                serde_json::from_str(&args).map_err(|e| format!("bad arguments: {e}"))?;
            dispatch(&method, &a)
        }));
        match result {
            Ok(Ok(v)) => json!({ "ok": v }),
            Ok(Err(e)) => json!({ "err": e }),
            Err(_) => json!({"err": format!("the core hit an internal error in {method}")}),
        }
    };
    CString::new(reply.to_string())
        .unwrap_or_else(|_| CString::new("{\"err\":\"reply held a NUL byte\"}").unwrap())
        .into_raw()
}

/// # Safety
/// `ptr` must have come from `utopia_call` and not been freed already.
#[no_mangle]
pub unsafe extern "C" fn utopia_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        drop(CString::from_raw(ptr));
    }
}

/// Highlights a whole document. Returns groups of four `u32`:
/// start (UTF-16 units), length (UTF-16 units), colour (0xRRGGBB) and flags
/// (1 bold, 2 italic, 4 underline). Text in the theme's default colour gets no
/// span. Returns NULL, with `out_len` 0, when there is nothing to colour.
///
/// # Safety
/// `text` must point at `len` bytes; `path` and `theme_id` must be valid
/// NUL-terminated strings; `out_len` must be writable.
#[no_mangle]
pub unsafe extern "C" fn utopia_highlight(
    text: *const u8,
    len: usize,
    path: *const c_char,
    theme_id: *const c_char,
    out_len: *mut usize,
) -> *mut u32 {
    *out_len = 0;
    if text.is_null() || len == 0 || path.is_null() || theme_id.is_null() {
        return std::ptr::null_mut();
    }
    let bytes = std::slice::from_raw_parts(text, len);
    let path = CStr::from_ptr(path).to_string_lossy().into_owned();
    let theme_id = CStr::from_ptr(theme_id).to_string_lossy().into_owned();
    let result = catch_unwind(AssertUnwindSafe(|| {
        let s = std::str::from_utf8(bytes).ok()?;
        Some(crate::highlight::spans(s, &path, &theme_id))
    }));
    match result {
        Ok(Some(v)) if !v.is_empty() => {
            let boxed = v.into_boxed_slice();
            *out_len = boxed.len();
            Box::into_raw(boxed) as *mut u32
        }
        _ => std::ptr::null_mut(),
    }
}

/// Sets the function that receives events from helper programs (language
/// servers, debug adapters, the extension host). It is called on background
/// threads with NUL-terminated JSON that is valid only during the call.
#[no_mangle]
pub extern "C" fn utopia_set_event_handler(handler: Option<extern "C" fn(*const c_char)>) {
    match handler {
        Some(f) => crate::rpc::set_sink(Some(Box::new(move |event| {
            if let Ok(text) = CString::new(event.to_string()) {
                f(text.as_ptr());
            }
        }))),
        None => crate::rpc::set_sink(None),
    }
}

/// # Safety
/// `ptr` and `len` must be exactly what `utopia_highlight` returned.
#[no_mangle]
pub unsafe extern "C" fn utopia_free_u32(ptr: *mut u32, len: usize) {
    if !ptr.is_null() {
        drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(ptr, len)));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unknown_method_is_an_error() {
        assert!(dispatch("nope", &json!({})).is_err());
    }

    #[test]
    fn call_round_trips_through_c_strings() {
        let m = CString::new("core.version").unwrap();
        let a = CString::new("{}").unwrap();
        unsafe {
            let out = utopia_call(m.as_ptr(), a.as_ptr());
            let text = CStr::from_ptr(out).to_string_lossy().into_owned();
            utopia_free_string(out);
            assert!(text.contains("\"ok\""), "{text}");
        }
    }
}
