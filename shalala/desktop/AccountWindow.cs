using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Shalala;

internal sealed class AccountWindow : Window
{
    readonly CloudLibrary cloud = new();
    readonly StackPanel form = new();
    readonly TextBox email = new() { MaxLength = 150 }, ticket = new() { MaxLength = 512 }, name = new() { MaxLength = 60 };
    readonly PasswordBox password = new() { MaxLength = 256 }, repeat = new() { MaxLength = 256 };
    readonly CheckBox remember = new() { Content = "Запомнить меня на этом компьютере", Foreground = Brushes.White, Margin = new Thickness(0, 14, 0, 0) };
    readonly TextBlock message = new() { Foreground = MainWindow.Brush("#ff91a4"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    string action = "login";
    bool pending;
    public AccountWindow(Window owner)
    {
        Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = "Shalala · Профиль"; Width = 450; SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 20;
        ResizeMode = ResizeMode.NoResize;
        Background = new LinearGradientBrush(Color.FromRgb(73, 14, 26), Color.FromRgb(17, 12, 16), 90);
        Foreground = Brushes.White; FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
        form.Margin = new Thickness(32, 23, 32, 28);
        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        ticket.TextChanged += (_, _) =>
        {
            if (pending) return;
            var link = ticket.Text.Trim();
            if (action == "reset" && link.StartsWith("https://preview.shalala.ru/music/account/activate#", StringComparison.Ordinal))
                ShowForm("activate");
            else if (action == "activate" && link.StartsWith("https://preview.shalala.ru/music/account/reset#", StringComparison.Ordinal))
                ShowForm("reset");
        };
        Closing += (_, e) => e.Cancel = pending;
        Closed += (_, _) => { password.Clear(); repeat.Clear(); ticket.Clear(); if (DialogResult != true) cloud.Stop(); };
        ShowForm("login");
    }
    void Text(string text, int size = 14)
    {
        form.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, Margin = new Thickness(0, 8, 0, 6) });
    }
    void Input(string label, Control field)
    {
        Text(label);
        field.Background = MainWindow.Brush("#231a20"); field.Foreground = Brushes.White;
        field.BorderBrush = MainWindow.Brush("#73515c"); field.Padding = new Thickness(10, 8, 10, 8);
        System.Windows.Automation.AutomationProperties.SetName(field, label);
        form.Children.Add(field);
    }
    void ActionButton(string title, string? next = null)
    {
        var b = new Button
        {
            Content = title,
            Background = MainWindow.Brush(next == null ? "#ca2045" : "#30232a"),
            Foreground = Brushes.White,
            Height = 38,
            Margin = new Thickness(0, 6, 0, 0),
            BorderThickness = new Thickness(0),
            IsDefault = next == null
        };
        if (next == null) b.Click += Submit; else b.Click += (_, _) => ShowForm(next);
        form.Children.Add(b);
    }
    void ShowForm(string mode)
    {
        form.Children.Clear(); action = mode;
        password.Clear(); repeat.Clear();
        if (mode is not ("activate" or "reset")) ticket.Clear();
        message.Text = "";
        Text(mode switch { "login" => "Войти в Shalala", "register" => "Регистрация", "recover" => "Восстановить пароль", "activate" => "Завершить регистрацию", _ => "Новый пароль" }, 26);
        if (mode == "login") Text("Уже были на старом сайте? Подтвердите почту один раз и задайте новый пароль.");
        if (mode is "activate" or "reset") Input("Ссылка или код из письма", ticket);
        else Input(mode == "register" ? "Электронная почта" : "Почта или логин", email);
        if (mode == "recover") Text("Укажите почту старого профиля или уникальный логин. По письму вы сможете задать новый пароль.", 13);
        if (mode == "activate") Input("Ваше имя", name);
        if (mode is "login" or "activate" or "reset")
        {
            Input(mode == "login" ? "Пароль" : "Новый пароль · от 10 символов", password);
            if (mode != "login") Input("Повторите пароль", repeat);
            if (mode != "reset") form.Children.Add(remember);
        }
        else Text("Скопируйте ссылку или код из письма в плеер. Срок действия — 30 минут.", 13);
        form.Children.Add(message);
        ActionButton(mode switch { "login" => "Войти", "register" or "recover" => "Запросить ссылку", "activate" => "Создать профиль", _ => "Сменить пароль" });
        if (mode == "login")
        {
            ActionButton("Первый вход после переноса", "recover");
            ActionButton("Создать профиль", "register");
            ActionButton("Забыли пароль?", "recover");
        }
        else
        {
            if (mode is "register" or "recover") ActionButton("У меня есть ссылка", mode == "register" ? "activate" : "reset");
            if (mode == "activate") ActionButton("У меня код переноса или сброса", "reset");
            if (mode == "reset") ActionButton("У меня код регистрации", "activate");
            ActionButton("Вернуться ко входу", "login");
        }
    }
    async void Submit(object sender, RoutedEventArgs e)
    {
        if (pending) return;
        if (action is "activate" or "reset" && password.Password != repeat.Password) { message.Text = "Пароли не совпадают."; return; }
        var key = ticket.Text.Trim().Split('#').Last();
        object data = action switch
        {
            "login" => new { email = email.Text.Trim(), password = password.Password },
            "activate" or "reset" => new { ticket = key, name = name.Text.Trim(), password = password.Password, repeat = repeat.Password },
            _ => new { email = email.Text.Trim() }
        };
        message.Foreground = MainWindow.Brush("#ff91a4");
        pending = true; form.IsEnabled = false; message.Text = "Подключение…";
        try
        {
            if (await cloud.AuthenticateAsync(action, data, remember.IsChecked == true))
            {
                cloud.Use(); pending = false; DialogResult = true; return;
            }
            if (action == "reset") { ShowForm("login"); message.Text = "Пароль изменён. Войдите в профиль."; }
            else
            {
                ShowForm(action == "register" ? "activate" : "reset");
                message.Foreground = Brushes.White;
                message.Text = cloud.AccountMessage ?? "Вставьте ссылку или код из письма Shalala.";
            }
        }
        catch (ProfileException failure) { message.Text = failure.Message; }
        catch (Exception) { message.Text = "Не удалось подключиться к Shalala. Попробуйте ещё раз."; }
        finally { pending = false; form.IsEnabled = true; }
    }
}
