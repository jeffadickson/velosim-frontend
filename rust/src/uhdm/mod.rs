//! Clean-room UHDM (Universal Hardware Data Model) layer with zero-dependency
//! wire-compatible Cap'n Proto `.uhdm` serialization and SystemVerilog elaboration.

pub mod capnp_wire;
pub mod elaborator;
pub mod graph;
pub mod schema;
pub mod vpi;

pub use elaborator::{ElaborationOptions, UhdmElaborator};
pub use graph::{UhdmDatabase, UhdmNode, UhdmNodeId};
pub use vpi::UhdmObjectType;
