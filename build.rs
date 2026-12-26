fn main() {
    slint_build::compile("ui/app.slint").unwrap();
    println!("cargo:rerun-if-changed=assets");
    winresource::WindowsResource::new()
        .set_icon_with_id("assets/app.ico", "1")
        .set_manifest_file("assets/app.manifest")
        .set("FileDescription", "Focus Mixer")
        .set("ProductName", "Focus Mixer")
        .set("LegalCopyright", "MIT License")
        .compile()
        .unwrap();
}
