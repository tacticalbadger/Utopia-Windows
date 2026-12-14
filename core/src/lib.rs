//! Utopia's core. The Swift app calls in through the C functions in `ffi`:
//! `utopia_call` takes a method name and JSON arguments and returns JSON;
//! `utopia_highlight` returns colour spans for a whole document.

pub mod alliance;
pub mod ffi;
pub mod fsops;
pub mod fuzzy;
pub mod git;
pub mod graph;
pub mod highlight;
pub mod jsonc;
pub mod rpc;
pub mod search;
pub mod theme;
pub mod update;
pub mod vsix;
