fn main() {
    let icon = "../src/QingDesk/Assets/QingDesk.ico";
    println!("cargo:rerun-if-changed={icon}");
    winresource::WindowsResource::new()
        .set_icon(icon)
        .set("ProductName", "清桌")
        .set("FileDescription", "清桌")
        .compile()
        .expect("Windows resource compiler");
}
