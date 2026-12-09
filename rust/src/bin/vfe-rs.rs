//! CLI frontend for vfe-rs supporting `--cst-json`, `--cst-json-mode`, `--uhdm`,
//! `--top`, `-G`/`--param`, `--single-unit`, `-E`/`--preprocess`, `-I <incdir>`, `-D <macro>`,
//! and `--std <version>`.

use std::collections::HashMap;
use std::env;
use std::fs;
use std::io::{self, Read};
use std::process;

use vfe::parsing::token_kind::TokenKind;
use vfe::parsing::{LanguageVersion, Preprocessor};
use vfe::syntax::{CSTJsonMode, ParseOptions, SyntaxTree};
use vfe::text::{JsonWriter, SourceManager};
use vfe::uhdm::build_cache::{self, UhdmCacheKey};
use vfe::uhdm::{ElaborationOptions, UhdmElaborator};
use vfe::CSTSerializer;

fn parse_param_override(spec: &str, out: &mut HashMap<String, i64>) -> bool {
    let Some(eq) = spec.find('=') else {
        return false;
    };
    if eq == 0 || eq + 1 >= spec.len() {
        return false;
    }
    let name = &spec[..eq];
    let mut val_s = &spec[eq + 1..];
    let neg = if let Some(rest) = val_s.strip_prefix('-') {
        val_s = rest;
        true
    } else {
        false
    };
    let parsed = if let Some(hex) = val_s.strip_prefix("0x").or_else(|| val_s.strip_prefix("0X")) {
        i64::from_str_radix(hex, 16)
    } else {
        val_s.parse::<i64>()
    };
    let Ok(v) = parsed else {
        return false;
    };
    out.insert(name.to_string(), if neg { -v } else { v });
    true
}

fn print_usage() {
    eprintln!(
        "Usage: vfe-rs [options] <file.sv>...\n\
         Options:\n\
           --cst-json <path>        Write CST JSON to <path> ('-' for stdout)\n\
           --cst-json-mode <mode>   full | no-whitespace | simple-trivia | no-trivia | simple-tokens\n\
           --uhdm <path>            Elaborate design and write binary Cap'n Proto .uhdm\n\
           --top <module>           Top module name for elaboration\n\
           -G, --param <NAME>=<VAL> Override top-module integer parameter\n\
           --single-unit            Compile all input files as a single compilation unit\n\
            --uhdm-dump              Print elaborated UHDM summary to stdout\n\
           --skip-identical         (default) Reuse an existing --uhdm output when all inputs hash identically\n\
           --no-skip-identical      Always re-elaborate and rewrite the --uhdm output\n\
           -E, --preprocess         Print preprocessed output and exit\n\
           -I <dir>                 Add include search directory\n\
           -D <name>[=<val>]        Predefine macro\n\
           -U <name>                Undefine macro\n\
           --std <ver>              1364-2005 | 1800-2017 | 1800-2023\n\
           --parse-only             Parse only (default)\n\
           --roundtrip              Print reconstructed source from CST\n\
           -h, --help               Show this help"
    );
}

fn main() {
    let args: Vec<String> = env::args().skip(1).collect();
    if args.is_empty() {
        print_usage();
        process::exit(1);
    }

    let mut files: Vec<String> = Vec::new();
    let mut include_dirs: Vec<String> = Vec::new();
    let mut predefines: Vec<String> = Vec::new();
    let mut undefines: Vec<String> = Vec::new();
    let mut param_overrides: HashMap<String, i64> = HashMap::new();
    let mut cst_json_out: Option<String> = None;
    let mut cst_json_mode = CSTJsonMode::Full;
    let mut uhdm_out: Option<String> = None;
    let mut top_module = String::new();
    let mut uhdm_dump = false;
    let mut single_unit = false;
    let mut skip_identical = true;
    let mut preprocess_only = false;
    let mut roundtrip = false;
    let mut lang_ver = LanguageVersion::V1800_2017;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "-h" | "--help" => {
                print_usage();
                return;
            }
            "--parse-only" => {}
            "-E" | "--preprocess" => preprocess_only = true,
            "--roundtrip" => roundtrip = true,
            "--skip-identical" => skip_identical = true,
            "--no-skip-identical" => skip_identical = false,
            "--single-unit" => single_unit = true,
            "--uhdm-dump" => uhdm_dump = true,
            "--uhdm" => {
                i += 1;
                if i >= args.len() {
                    eprintln!("error: --uhdm requires an argument");
                    process::exit(1);
                }
                uhdm_out = Some(args[i].clone());
            }
            "--top" => {
                i += 1;
                if i >= args.len() {
                    eprintln!("error: --top requires an argument");
                    process::exit(1);
                }
                top_module = args[i].clone();
            }
            "-G" | "--param" => {
                let flag = args[i].clone();
                i += 1;
                if i >= args.len() || !parse_param_override(&args[i], &mut param_overrides) {
                    eprintln!("error: expected NAME=VAL after {flag}");
                    process::exit(1);
                }
            }
            "--cst-json" => {
                i += 1;
                if i >= args.len() {
                    eprintln!("error: --cst-json requires an argument");
                    process::exit(1);
                }
                cst_json_out = Some(args[i].clone());
            }
            "--cst-json-mode" => {
                i += 1;
                if i >= args.len() {
                    eprintln!("error: --cst-json-mode requires an argument");
                    process::exit(1);
                }
                match CSTJsonMode::from_str(&args[i]) {
                    Some(m) => cst_json_mode = m,
                    None => {
                        eprintln!("error: unknown --cst-json-mode '{}'", args[i]);
                        process::exit(1);
                    }
                }
            }
            "-I" => {
                i += 1;
                if i < args.len() {
                    include_dirs.push(args[i].clone());
                }
            }
            "-D" => {
                i += 1;
                if i < args.len() {
                    predefines.push(args[i].clone());
                }
            }
            "-U" => {
                i += 1;
                if i < args.len() {
                    undefines.push(args[i].clone());
                }
            }
            "--std" => {
                i += 1;
                if i < args.len() {
                    match LanguageVersion::from_str(&args[i]) {
                        Some(v) => lang_ver = v,
                        None => {
                            eprintln!("error: unsupported --std '{}'", args[i]);
                            process::exit(1);
                        }
                    }
                }
            }
            s if s.starts_with("-I") => include_dirs.push(s[2..].to_string()),
            s if s.starts_with("-D") => predefines.push(s[2..].to_string()),
            s if s.starts_with("-U") => undefines.push(s[2..].to_string()),
            s if s.starts_with("-G") => {
                if !parse_param_override(&s[2..], &mut param_overrides) {
                    eprintln!("error: invalid -G override '{}'", &s[2..]);
                    process::exit(1);
                }
            }
            s if s.starts_with("--param=") => {
                let v = &s["--param=".len()..];
                if !parse_param_override(v, &mut param_overrides) {
                    eprintln!("error: invalid --param override '{v}'");
                    process::exit(1);
                }
            }
            s if s.starts_with("--uhdm=") => {
                uhdm_out = Some(s["--uhdm=".len()..].to_string());
            }
            s if s.starts_with("--top=") => {
                top_module = s["--top=".len()..].to_string();
            }
            s if s.starts_with("--cst-json=") => {
                cst_json_out = Some(s["--cst-json=".len()..].to_string());
            }
            s if s.starts_with("--cst-json-mode=") => {
                let v = &s["--cst-json-mode=".len()..];
                cst_json_mode = CSTJsonMode::from_str(v).unwrap_or_else(|| {
                    eprintln!("error: unknown --cst-json-mode '{v}'");
                    process::exit(1);
                });
            }
            s => files.push(s.to_string()),
        }
        i += 1;
    }

    let mut options = ParseOptions::with_language_version(lang_ver);
    options.preprocessor.predefines = predefines;
    options.preprocessor.undefines = undefines;

    if preprocess_only {
        if single_unit && files.len() > 1 {
            let mut sm = SourceManager::new();
            for inc in &include_dirs {
                sm.add_user_directories(inc);
            }
            let mut buffers = Vec::with_capacity(files.len());
            for f in &files {
                let buf = if f == "-" {
                    let mut s = String::new();
                    io::stdin().read_to_string(&mut s).unwrap();
                    sm.assign_text_with_name("<stdin>", s)
                } else {
                    sm.read_source(f).unwrap_or_else(|e| {
                        eprintln!("error: {f}: {e}");
                        process::exit(1);
                    })
                };
                buffers.push(buf);
            }
            let mut diags = vfe::Diagnostics::new();
            let mut pp = Preprocessor::new(&mut sm, &mut diags, options.preprocessor.clone());
            for buf in buffers.into_iter().rev() {
                pp.push_source(buf);
            }
            let mut out = String::new();
            loop {
                let tok = pp.next();
                for t in tok.trivia() {
                    if !matches!(
                        t.kind,
                        vfe::TriviaKind::Directive | vfe::TriviaKind::DisabledText
                    ) {
                        out.push_str(&t.to_text());
                    }
                }
                if tok.kind == TokenKind::EndOfFile {
                    break;
                }
                out.push_str(tok.raw_text());
            }
            print!("{out}");
            if !diags.is_empty() {
                let engine = vfe::DiagnosticEngine::new(&sm);
                eprint!("{}", engine.report_all(&diags));
            }
            return;
        }
        for f in &files {
            let mut sm = SourceManager::new();
            for inc in &include_dirs {
                sm.add_user_directories(inc);
            }
            let buf = if f == "-" {
                let mut s = String::new();
                io::stdin().read_to_string(&mut s).unwrap();
                sm.assign_text_with_name("<stdin>", s)
            } else {
                sm.read_source(f).unwrap_or_else(|e| {
                    eprintln!("error: {f}: {e}");
                    process::exit(1);
                })
            };
            let mut diags = vfe::Diagnostics::new();
            let mut pp = Preprocessor::new(&mut sm, &mut diags, options.preprocessor.clone());
            pp.push_source(buf);
            let mut out = String::new();
            loop {
                let tok = pp.next();
                for t in tok.trivia() {
                    if !matches!(
                        t.kind,
                        vfe::TriviaKind::Directive | vfe::TriviaKind::DisabledText
                    ) {
                        out.push_str(&t.to_text());
                    }
                }
                if tok.kind == TokenKind::EndOfFile {
                    break;
                }
                out.push_str(tok.raw_text());
            }
            print!("{out}");
            if !diags.is_empty() {
                let engine = vfe::DiagnosticEngine::new(&sm);
                eprint!("{}", engine.report_all(&diags));
            }
        }
        return;
    }

    let cache_key: Option<UhdmCacheKey> = match &uhdm_out {
        Some(_)
            if skip_identical
                && !uhdm_dump
                && cst_json_out.is_none()
                && !roundtrip
                && !files.iter().any(|f| f == "-") =>
        {
            Some(UhdmCacheKey {
                top_module: top_module.clone(),
                language_version: lang_ver,
                single_unit,
                input_files: files.clone(),
                include_dirs: include_dirs.clone(),
                predefines: options.preprocessor.predefines.clone(),
                undefines: options.preprocessor.undefines.clone(),
                param_overrides: param_overrides.clone(),
            })
        }
        _ => None,
    };
    if let (Some(key), Some(out_path)) = (&cache_key, &uhdm_out) {
        if build_cache::try_check_hit(std::path::Path::new(out_path), key) {
            return;
        }
    }

    let mut trees = Vec::new();
    let mut had_errors = false;

    if single_unit && files.len() > 1 {
        let mut sm = SourceManager::new();
        for inc in &include_dirs {
            sm.add_user_directories(inc);
        }
        let mut buffers = Vec::with_capacity(files.len());
        for f in &files {
            let buf = if f == "-" {
                let mut s = String::new();
                io::stdin().read_to_string(&mut s).unwrap();
                sm.assign_text_with_name("<stdin>", s)
            } else {
                sm.read_source(f).unwrap_or_else(|e| {
                    eprintln!("error: {f}: {e}");
                    process::exit(1);
                })
            };
            buffers.push(buf);
        }
        let tree = SyntaxTree::from_buffers(&buffers, sm, options.clone());
        if !tree.diagnostics().is_empty() {
            eprint!("{}", tree.format_diagnostics());
        }
        if tree.diagnostics().has_errors() {
            had_errors = true;
        }
        if roundtrip {
            print!("{}", tree.to_source_string());
        }
        trees.push(tree);
    } else {
        for f in &files {
            let mut sm = SourceManager::new();
            for inc in &include_dirs {
                sm.add_user_directories(inc);
            }
            let tree = if f == "-" {
                let mut s = String::new();
                io::stdin().read_to_string(&mut s).unwrap();
                let buf = sm.assign_text_with_name("<stdin>", s);
                SyntaxTree::from_buffer(buf, sm, options.clone())
            } else {
                SyntaxTree::from_file_with_options(f, sm, options.clone()).unwrap_or_else(|e| {
                    eprintln!("error: {f}: {e}");
                    process::exit(1);
                })
            };

            if !tree.diagnostics().is_empty() {
                eprint!("{}", tree.format_diagnostics());
            }
            if tree.diagnostics().has_errors() {
                had_errors = true;
            }
            if roundtrip {
                print!("{}", tree.to_source_string());
            }
            trees.push(tree);
        }
    }

    if let Some(out_path) = cst_json_out {
        let total_src: usize = trees
            .iter()
            .map(|t| t.source_manager().total_source_len())
            .sum();
        let mult = if cst_json_mode == CSTJsonMode::Full { 64 } else { 16 };
        let cap = (total_src * mult).clamp(4096, 128 * 1024 * 1024);
        let mut writer = JsonWriter::with_capacity(cap);
        writer.set_pretty_print(true);
        if trees.len() == 1 {
            let mut ser = CSTSerializer::new(&mut writer, cst_json_mode);
            ser.serialize_tree(trees[0].root(), Some(trees[0].source_manager()));
        } else {
            writer.start_array();
            for tree in &trees {
                let mut ser = CSTSerializer::new(&mut writer, cst_json_mode);
                ser.serialize_tree(tree.root(), Some(tree.source_manager()));
            }
            writer.end_array();
        }
        let mut json = writer.into_string();
        json.push('\n');
        if out_path == "-" {
            use std::io::Write;
            let _ = io::stdout().lock().write_all(json.as_bytes());
        } else {
            fs::write(&out_path, json.as_bytes()).unwrap_or_else(|e| {
                eprintln!("error writing {out_path}: {e}");
                process::exit(1);
            });
        }
    }

    // Hash sources/includes on a background thread while elaboration and serialization run.
    let dep_hash = if cache_key.is_some() && !had_errors {
        let loaded: Vec<std::path::PathBuf> = trees
            .iter()
            .flat_map(|t| t.source_manager().loaded_file_paths())
            .collect();
        Some(build_cache::begin_hash_dependencies(loaded))
    } else {
        None
    };

    if uhdm_out.is_some() || uhdm_dump {
        let mut eopts = ElaborationOptions::new();
        eopts.top_module = top_module;
        eopts.param_overrides = param_overrides;
        let tree_refs: Vec<&SyntaxTree> = trees.iter().collect();
        let db = UhdmElaborator::elaborate(&tree_refs, &eopts);
        for err in db.elaboration_errors() {
            eprintln!("elaboration error: {err}");
            had_errors = true;
        }
        if db.elaboration_errors().is_empty() {
            if uhdm_dump {
                print!("{}", db.dump_summary());
            }
            if let Some(out_path) = uhdm_out {
                if let Err(e) = db.save(&out_path) {
                    eprintln!("error writing {out_path}: {e}");
                    process::exit(1);
                }
                if let (Some(key), Some(handle), false) = (&cache_key, dep_hash, had_errors) {
                    build_cache::save_manifest(std::path::Path::new(&out_path), key, handle);
                }
            }
        }
    }

    if had_errors {
        process::exit(1);
    }
}
