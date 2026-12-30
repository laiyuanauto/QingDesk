fn main() {
    let icon = "../src/QingDesk/Assets/QingDesk.ico";
    println!("cargo:rerun-if-changed={icon}");
    winresource::WindowsResource::new()
        .set_icon(icon)
        .set("ProductName", "清桌 Rust")
        .set("FileDescription", "QingDesk Rust")
        .compile()
        .expect("Windows resource compiler");
}
