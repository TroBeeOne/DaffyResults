using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using Microsoft.VisualStudio.Shell;

namespace ResultsHistory
{
    /// <summary>
    /// Styles that bind to SSMS's own theme colours (DynamicResource on the shell's ThemeResourceKeys),
    /// so the window follows Light / Dark / Blue and live theme switches.
    /// </summary>
    internal static class Theme
    {
        private const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                    xmlns:ui='clr-namespace:Microsoft.VisualStudio.PlatformUI;assembly=Microsoft.VisualStudio.Shell.15.0'>

  <Style x:Key='Grip' TargetType='Thumb'>
    <Setter Property='Width' Value='6'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Cursor' Value='SizeWE'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Thumb'><Border Background='{TemplateBinding Background}'/></ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Tabs -->
  <Style TargetType='TabControl'>
    <Setter Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowBackgroundBrushKey}}'/>
    <Setter Property='BorderBrush' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowBorderBrushKey}}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TabControl'>
          <DockPanel>
            <!-- Tab row: tabs, with the search control (TabControl.Tag) at the right end of the same row. -->
            <DockPanel DockPanel.Dock='Top'>
              <ContentPresenter DockPanel.Dock='Right' Content='{TemplateBinding Tag}' VerticalAlignment='Center' Margin='4,2,4,0'/>
              <TabPanel IsItemsHost='True' Margin='2,2,2,0' Background='Transparent'/>
            </DockPanel>
            <Border BorderThickness='0,1,0,0' BorderBrush='{TemplateBinding BorderBrush}' Background='{TemplateBinding Background}'>
              <ContentPresenter ContentSource='SelectedContent'/>
            </Border>
          </DockPanel>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType='TabItem'>
    <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabTextBrushKey}}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TabItem'>
          <Border x:Name='Bd' Padding='8,3,4,3' Margin='0,0,1,0'
                  Background='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabGradientBeginBrushKey}}'>
            <ContentPresenter ContentSource='Header' VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabMouseOverBackgroundBeginBrushKey}}'/>
              <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabMouseOverTextBrushKey}}'/>
            </Trigger>
            <Trigger Property='IsSelected' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabSelectedTabBrushKey}}'/>
              <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTabSelectedActiveTextBrushKey}}'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Grid -->
  <Style TargetType='DataGrid'>
    <Setter Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowBackgroundBrushKey}}'/>
    <Setter Property='RowBackground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowBackgroundBrushKey}}'/>
    <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTextBrushKey}}'/>
    <Setter Property='BorderBrush' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowBorderBrushKey}}'/>
    <Setter Property='HorizontalGridLinesBrush' Value='{DynamicResource {x:Static ui:HeaderColors.SeparatorLineBrushKey}}'/>
    <Setter Property='VerticalGridLinesBrush' Value='{DynamicResource {x:Static ui:HeaderColors.SeparatorLineBrushKey}}'/>
  </Style>

  <Style TargetType='DataGridCell'>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='Padding' Value='4,1,4,1'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='DataGridCell'>
          <Border Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}'>
            <ContentPresenter/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='IsSelected' Value='True'>
        <Setter Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.SystemHighlightBrushKey}}'/>
        <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.SystemHighlightTextBrushKey}}'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style TargetType='DataGridColumnHeader'>
    <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:HeaderColors.DefaultTextBrushKey}}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='DataGridColumnHeader'>
          <Grid>
            <Border Padding='4,2,4,2' BorderThickness='0,0,1,1'
                    Background='{DynamicResource {x:Static ui:HeaderColors.DefaultBrushKey}}'
                    BorderBrush='{DynamicResource {x:Static ui:HeaderColors.SeparatorLineBrushKey}}'>
              <ContentPresenter VerticalAlignment='Center'/>
            </Border>
            <Thumb x:Name='PART_LeftHeaderGripper' HorizontalAlignment='Left' Style='{StaticResource Grip}'/>
            <Thumb x:Name='PART_RightHeaderGripper' HorizontalAlignment='Right' Style='{StaticResource Grip}'/>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Row numbers, like SSMS's grid -->
  <Style TargetType='DataGridRowHeader'>
    <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:HeaderColors.DefaultTextBrushKey}}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='DataGridRowHeader'>
          <Border Padding='6,1,6,1' BorderThickness='0,0,1,1' MinWidth='28'
                  Background='{DynamicResource {x:Static ui:HeaderColors.DefaultBrushKey}}'
                  BorderBrush='{DynamicResource {x:Static ui:HeaderColors.SeparatorLineBrushKey}}'>
            <ContentPresenter HorizontalAlignment='Right' VerticalAlignment='Center'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Top-left corner (select all) -->
  <Style x:Key='{ComponentResourceKey ResourceId=DataGridSelectAllButtonStyle, TypeInTargetAssembly={x:Type DataGrid}}' TargetType='Button'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border BorderThickness='0,0,1,1'
                  Background='{DynamicResource {x:Static ui:HeaderColors.DefaultBrushKey}}'
                  BorderBrush='{DynamicResource {x:Static ui:HeaderColors.SeparatorLineBrushKey}}'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Small flat close (X) button on tabs -->
  <Style x:Key='TabClose' TargetType='Button'>
    <Setter Property='Foreground' Value='{Binding Foreground, RelativeSource={RelativeSource AncestorType=TabItem}}'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border x:Name='Bd' Background='{TemplateBinding Background}' Padding='3,0,3,0' Margin='6,0,0,0'>
            <ContentPresenter VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.CommandBarMenuItemMouseOverBrushKey}}'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Flat icon buttons of the search control -->
  <Style x:Key='SearchFlat' TargetType='ButtonBase'>
    <Setter Property='Foreground' Value='{DynamicResource {x:Static ui:EnvironmentColors.ToolWindowTextBrushKey}}'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ButtonBase'>
          <Border x:Name='Bd' Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}' MinHeight='20' MinWidth='22'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.CommandBarMenuItemMouseOverBrushKey}}'/>
            </Trigger>
            <Trigger Property='IsPressed' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource {x:Static ui:EnvironmentColors.CommandBarMouseDownBackgroundBeginBrushKey}}'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

        private static ResourceDictionary _cached;

        /// <summary>Returns the themed resources, or null if they cannot be built (then WPF defaults are used).</summary>
        public static ResourceDictionary Create()
        {
            try
            {
                var rd = _cached ?? (_cached = (ResourceDictionary)XamlReader.Parse(Xaml));
                // Reuse SSMS's own themed scrollbars when available.
                if (!rd.Contains(typeof(ScrollBar)) && Application.Current?.TryFindResource(VsResourceKeys.ScrollBarStyleKey) is Style sb)
                    rd[typeof(ScrollBar)] = sb;
                return rd;
            }
            catch (Exception ex)
            {
                Log.Error("Theme", ex);
                return null;
            }
        }
    }
}
