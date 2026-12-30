fn main() {
    println!("cargo:rerun-if-changed=../desktop/Shalala.ico");
    winresource::WindowsResource::new()
        .set_icon("../desktop/Shalala.ico")
        .set("ProductName", "Shalala")
        .set("FileDescription", "Shalala 2 Desktop")
        .compile()
        .expect("Windows resource compiler");
}
